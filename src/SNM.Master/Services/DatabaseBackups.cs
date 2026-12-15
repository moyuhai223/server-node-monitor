using System.Globalization;
using Microsoft.Data.Sqlite;
using SNM.Master.Api;

namespace SNM.Master.Services;

public sealed record BackupInfo(string Id, DateTime CreatedUtc, long Bytes);

public sealed class DatabaseBackups(DataPaths paths)
{
    private const int Limit = 10;
    public const int VacuumTimeoutSeconds = 600;
    private readonly SemaphoreSlim _writer = new(1);
    private string Root(bool scheduled) => Path.Combine(paths.BackupsDir, scheduled ? "scheduled" : "manual");
    private static readonly UnixFileMode PrivateDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static bool ValidId(string id, bool scheduled) => scheduled
        ? DateOnly.TryParseExact(id, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        : Guid.TryParseExact(id, "N", out _);

    private string EnsureRoot(bool scheduled)
    {
        var root = Root(scheduled);
        foreach (var dir in new[] { paths.BackupsDir, root })
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
            else Directory.CreateDirectory(dir, PrivateDir);
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("备份目录不能是链接");
        }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, PrivateDir);
        return root;
    }

    private static BackupInfo Info(FileInfo file) => new(Path.GetFileNameWithoutExtension(file.Name), file.LastWriteTimeUtc, file.Length);
    public BackupInfo[] List(bool scheduled = false) => new DirectoryInfo(EnsureRoot(scheduled)).EnumerateFiles("*.db")
        .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 && ValidId(Path.GetFileNameWithoutExtension(f.Name), scheduled))
        .Select(Info).OrderByDescending(f => f.CreatedUtc).ToArray();

    private string Existing(string id, bool scheduled)
    {
        if (!ValidId(id, scheduled)) throw ApiException.NotFound();
        var name = scheduled ? id : Guid.ParseExact(id, "N").ToString("N");
        var file = Path.Combine(EnsureRoot(scheduled), name + ".db");
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw ApiException.NotFound();
        return file;
    }
    public RestoreInfo Compatibility(string id, bool scheduled = false)
    {
        var file = Existing(id, scheduled);
        try { return OfflineRestore.Inspect(file, full: false); }
        catch (Exception ex) when (ex is InvalidDataException or SqliteException)
        { throw ApiException.BadRequest("备份与当前 Master 不兼容：" + ex.Message); }
    }
    public string RestoreScript(string id, bool scheduled = false)
    {
        Compatibility(id, scheduled);
        using var source = typeof(DatabaseBackups).Assembly.GetManifestResourceStream("restore-master.sh")!;
        using var reader = new StreamReader(source);
        var data = "'" + paths.DataDir.Replace("'", "'\"'\"'") + "'";
        var safeId = scheduled ? DateOnly.ParseExact(id, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Guid.ParseExact(id, "N").ToString("N");
        var kind = scheduled ? "scheduled" : "manual";
        return reader.ReadToEnd().Replace("\r\n", "\n").Replace("@@KIND@@", kind).Replace("@@ID@@", safeId).Replace("@@DATA@@", data);
    }
    public Stream Open(string id, bool scheduled = false)
    {
        try { return new FileStream(Existing(id, scheduled), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { throw ApiException.NotFound(); }
    }
    public Task DeleteAsync(string id, CancellationToken ct) => DeleteAsync(id, scheduled: false, ct);

    public async Task DeleteAsync(string id, bool scheduled, CancellationToken ct)
    {
        await _writer.WaitAsync(ct);
        try { File.Delete(Existing(id, scheduled)); }
        finally { _writer.Release(); }
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    public Task<BackupInfo> CreateAsync(CancellationToken ct) => CreateCoreAsync(null, 0, ct);

    internal Task<BackupInfo> CreateScheduledAsync(DateOnly day, int keep, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keep, 30);
        return CreateCoreAsync(day, keep, ct);
    }

    private async Task<BackupInfo> CreateCoreAsync(DateOnly? day, int keep, CancellationToken ct)
    {
        if (!await _writer.WaitAsync(0, ct)) throw ApiException.Business(409, 409, "另一项备份操作正在进行");
        try
        {
            var scheduled = day.HasValue;
            if (!scheduled && List().Length >= Limit) throw ApiException.Business(409, 409, "已达 10 份上限，请先下载并删除不需要的备份");
            var id = day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? Guid.NewGuid().ToString("N");
            var root = EnsureRoot(scheduled);
            var final = Path.Combine(root, id + ".db");
            if (scheduled && File.Exists(final))
            {
                // A restart can fall between publishing a verified snapshot and recording the day's outcome.
                await Task.Run(() => Verify(Existing(id, true), ct), ct);
            }
            else
            {
                var tmp = Path.Combine(root, id + ".partial");
                try
                {
                    File.Delete(tmp); // a previous interrupted VACUUM is never a published snapshot
                    await Task.Run(() =>
                    {
                        using (var live = Connect(paths.DbPath, SqliteOpenMode.ReadWrite))
                        using (var cmd = live.CreateCommand())
                        {
                            cmd.CommandTimeout = VacuumTimeoutSeconds;
                            cmd.CommandText = "VACUUM INTO $file";
                            cmd.Parameters.AddWithValue("$file", tmp);
                            using var reg = ct.Register(() => { try { cmd.Cancel(); } catch { } });
                            cmd.ExecuteNonQuery();
                        }
                        ct.ThrowIfCancellationRequested();
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        Verify(tmp, ct);
                    }, ct);
                    ct.ThrowIfCancellationRequested();
                    File.Move(tmp, final);
                }
                finally { File.Delete(tmp); }
            }
            if (scheduled)
            {
                // Protect today's snapshot even if the site changes timezone or its clock is corrected.
                foreach (var stale in List(true).Where(f => f.Id != id).OrderByDescending(f => f.Id, StringComparer.Ordinal).Skip(keep - 1))
                    File.Delete(Existing(stale.Id, true));
            }
            return Info(new FileInfo(final));
        }
        finally { _writer.Release(); }
    }

    private static void Verify(string path, CancellationToken ct)
    {
        using var copy = Connect(path, SqliteOpenMode.ReadOnly);
        using var check = copy.CreateCommand();
        check.CommandTimeout = VacuumTimeoutSeconds;
        check.CommandText = "PRAGMA quick_check";
        using var reg = ct.Register(() => { try { check.Cancel(); } catch { } });
        if (!Equals(check.ExecuteScalar(), "ok")) throw new IOException("数据库快照校验失败");
    }
}
