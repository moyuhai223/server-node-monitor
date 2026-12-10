using Microsoft.Data.Sqlite;
using SNM.Master.Api;

namespace SNM.Master.Services;

public sealed record BackupInfo(string Id, DateTime CreatedUtc, long Bytes);

public sealed class DatabaseBackups(DataPaths paths)
{
    private const int Limit = 10;
    private readonly SemaphoreSlim _writer = new(1);
    private string Root => Path.Combine(paths.BackupsDir, "manual");
    private static readonly UnixFileMode PrivateDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private void EnsureRoot()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Root);
        else Directory.CreateDirectory(Root, PrivateDir);
        foreach (var dir in new[] { paths.BackupsDir, Root })
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("备份目录不能是符号链接");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Root, PrivateDir);
    }

    private static BackupInfo Info(FileInfo f) => new(Path.GetFileNameWithoutExtension(f.Name), f.LastWriteTimeUtc, f.Length);
    public BackupInfo[] List()
    {
        EnsureRoot();
        return new DirectoryInfo(Root).EnumerateFiles("*.db").Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 && Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out _))
            .Select(Info).OrderByDescending(f => f.CreatedUtc).ToArray();
    }
    private string Existing(string id)
    {
        EnsureRoot();
        if (!Guid.TryParseExact(id, "N", out var guid)) throw ApiException.NotFound();
        var path = Path.Combine(Root, guid.ToString("N") + ".db");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw ApiException.NotFound();
        return path;
    }
    public RestoreInfo Compatibility(string id)
    {
        var file = Existing(id);
        try { return OfflineRestore.Inspect(file, full: false); }
        catch (Exception ex) when (ex is InvalidDataException or SqliteException)
        { throw ApiException.BadRequest("备份与当前 Master 不兼容：" + ex.Message); }
    }
    public string RestoreScript(string id)
    {
        Compatibility(id);
        using var source = typeof(DatabaseBackups).Assembly.GetManifestResourceStream("restore-master.sh")!;
        using var reader = new StreamReader(source);
        var data = "'" + paths.DataDir.Replace("'", "'\"'\"'") + "'";
        return reader.ReadToEnd().Replace("\r\n", "\n").Replace("@@ID@@", Guid.ParseExact(id, "N").ToString("N")).Replace("@@DATA@@", data);
    }
    public Stream Open(string id)
    {
        try { return new FileStream(Existing(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { throw ApiException.NotFound(); }
    }
    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        await _writer.WaitAsync(ct);
        try { File.Delete(Existing(id)); }
        finally { _writer.Release(); }
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    public async Task<BackupInfo> CreateAsync(CancellationToken ct)
    {
        if (!await _writer.WaitAsync(0, ct)) throw ApiException.Business(409, 409, "另一项备份操作正在进行");
        try
        {
            if (List().Length >= Limit) throw ApiException.Business(409, 409, "已达 10 份上限，请先下载并删除不需要的备份");
            var id = Guid.NewGuid().ToString("N");
            var tmp = Path.Combine(Root, id + ".partial");
            var final = Path.ChangeExtension(tmp, ".db");
            try
            {
                await Task.Run(() =>
                {
                    using (var live = Connect(paths.DbPath, SqliteOpenMode.ReadWrite))
                    using (var cmd = live.CreateCommand())
                    {
                        cmd.CommandText = "VACUUM INTO $file";
                        cmd.Parameters.AddWithValue("$file", tmp);
                        cmd.ExecuteNonQuery();
                    }
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    using var copy = Connect(tmp, SqliteOpenMode.ReadOnly);
                    using var check = copy.CreateCommand();
                    check.CommandText = "PRAGMA quick_check";
                    if (!Equals(check.ExecuteScalar(), "ok")) throw new IOException("数据库快照校验失败");
                }, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(tmp, final);
                return Info(new FileInfo(final));
            }
            finally { File.Delete(tmp); }
        }
        finally { _writer.Release(); }
    }
}
