using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SNM.Master.Data;

namespace SNM.Master.Services;

public sealed record RestoreInfo(string Schema, string CurrentSchema, bool NeedsMigration, long Bytes);

/// <summary>Offline database replacement. Only the holder of the Master lease may modify the live database set.</summary>
public sealed class OfflineRestore(DataPaths paths)
{
    private static readonly string[] Members = ["snm.db", "snm.db-wal", "snm.db-shm", "snm.db-journal"];
    private static readonly UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private string Marker => Path.Combine(paths.DataDir, ".restore-pending.json");
    private sealed record Ticket(string Id, string Phase);
    private string Archive(string id) => Path.Combine(paths.DataDir, ".snm-restore-" + Guid.ParseExact(id, "N").ToString("N"));
    public bool Pending => File.Exists(Marker);

    public static FileStream Acquire(DataPaths paths)
    {
        var name = Path.Combine(paths.DataDir, ".snm-master.lock");
        RejectLink(name);
        try { return new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new IOException("无法取得数据目录独占锁；请先停止 Master，并确认没有其他恢复进程。", e); }
    }
    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new InvalidDataException("恢复路径不得是链接：" + Path.GetFileName(path));
    }
    private static void PrivateDir(string dir)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, Private | UnixFileMode.UserExecute);
    }
    private static FileStream Create(string path)
    {
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = Private;
        return new FileStream(path, opts);
    }
    private static void Copy(string from, string to)
    {
        RejectLink(from);
        using var input = File.OpenRead(from); using var output = Create(to);
        input.CopyTo(output); output.Flush(true);
    }
    private static string Hash(string file) { using var f = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(f)); }
    private static void WriteJson<T>(string file, T value)
    {
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = Create(tmp)) { JsonSerializer.Serialize(output, value); output.Flush(true); }
            File.Move(tmp, file, true);
        }
        finally { File.Delete(tmp); }
    }
    private Ticket ReadTicket()
    {
        RejectLink(Marker);
        var t = JsonSerializer.Deserialize<Ticket>(File.ReadAllBytes(Marker)) ?? throw new InvalidDataException("恢复标记损坏");
        if (!Guid.TryParseExact(t.Id, "N", out _) || t.Phase is not ("preparing" or "trial" or "testing" or "accepted"))
            throw new InvalidDataException("恢复标记无效；保留文件，拒绝启动");
        return t;
    }
    private static readonly Lazy<string[]> Known = new(() => {
        using var db = new SnmDbContext(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite("Data Source=:memory:").Options);
        return db.Database.GetMigrations().ToArray();
    });

    public static RestoreInfo Inspect(string file, bool full = true)
    {
        file = Path.GetFullPath(file); RejectLink(file);
        if (!File.Exists(file)) throw new FileNotFoundException("找不到备份文件");
        foreach (var suffix in new[]{"-wal", "-shm", "-journal"})
            if (File.Exists(file + suffix)) throw new InvalidDataException("仅接受独立快照，不接受带 WAL、SHM 或 journal 的数据库");
        long length;
        using (var src = File.OpenRead(file))
        {
            Span<byte> header = stackalloc byte[16]; length = src.Length;
            if (length < 100) throw new InvalidDataException("文件不是 SQLite 数据库");
            src.ReadExactly(header);
            if (!header.SequenceEqual("SQLite format 3\0"u8)) throw new InvalidDataException("SQLite 文件头无效");
        }
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(file).AbsoluteUri + "?immutable=1", Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        conn.Open(); using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA trusted_schema=OFF"; cmd.ExecuteNonQuery();
        if (full) { cmd.CommandText = "PRAGMA quick_check"; if (!Equals(cmd.ExecuteScalar(), "ok")) throw new InvalidDataException("SQLite quick_check 未通过"); }
        cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('Nodes','Settings','AdminUsers','__EFMigrationsHistory')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 4) throw new InvalidDataException("不是受支持的 SNM 数据库");
        cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
        var versions = new List<string>(); using (var reader = cmd.ExecuteReader()) while (reader.Read()) versions.Add(reader.GetString(0));
        var known = Known.Value;
        if (versions.Count == 0 || !versions.SequenceEqual(known.Take(versions.Count))) throw new InvalidDataException("数据库迁移版本未知、过新或不连续，拒绝恢复");
        return new(versions[^1], known[^1], versions.Count != known.Length, length);
    }
    internal static void RequireSpace(long available, long incoming, long original)
    {
        if (available < checked(incoming + 2 * original + 64L * 1024 * 1024)) throw new IOException("数据卷空间不足（须容纳快照、原库安全副本、回滚临时文件及 64 MiB 余量）");
    }
    public RestoreInfo Preflight(string source)
    {
        if (!Directory.Exists(paths.DataDir) || !File.Exists(paths.DbPath)) throw new IOException("目标数据目录中没有 snm.db，请核对 --data-dir");
        if (Path.GetFullPath(source).Equals(paths.DbPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new IOException("不能从正在使用的数据库路径恢复");
        RejectLink(paths.DataDir);
        var info = Inspect(source);
        long old = 0; foreach (var name in Members) { var f = Path.Combine(paths.DataDir, name); RejectLink(f); if (File.Exists(f)) old = checked(old + new FileInfo(f).Length); }
        var volume = DriveInfo.GetDrives().Where(d => d.IsReady && !Path.IsPathRooted(Path.GetRelativePath(d.Name, paths.DataDir)) && !Path.GetRelativePath(d.Name, paths.DataDir).StartsWith("..", StringComparison.Ordinal)).MaxBy(d => d.Name.Length)
            ?? throw new IOException("无法识别数据卷");
        RequireSpace(volume.AvailableFreeSpace, info.Bytes, old);
        return info;
    }
    // Caller owns the lease. Original files are copied before changing *any* live member.
    public string Apply(string source)
    {
        if (Pending) throw new IOException("已有待验证的恢复，先启动 Master 或执行 restore --rollback");
        Preflight(source);
        var id = Guid.NewGuid().ToString("N"); var dir = Archive(id); PrivateDir(dir);
        var candidate = Path.Combine(dir, "candidate.db"); Copy(source, candidate); Inspect(candidate);
        var hashes = new Dictionary<string,string>();
        foreach (var name in Members)
        {
            var live = Path.Combine(paths.DataDir, name); if (!File.Exists(live)) continue;
            var backup = Path.Combine(dir, name); Copy(live, backup); hashes.Add(name, Hash(backup));
        }
        WriteJson(Path.Combine(dir, "manifest.json"), hashes);
        WriteJson(Marker, new Ticket(id, "preparing"));
        try
        {
            foreach (var member in Members.Skip(1)) File.Delete(Path.Combine(paths.DataDir, member));
            File.Move(candidate, paths.DbPath, true);
            WriteJson(Marker, new Ticket(id, "trial"));
        }
        catch { Rollback(); throw; }
        return id;
    }
    public void Rollback()
    {
        var t = ReadTicket(); if (t.Phase == "accepted") throw new IOException("该恢复已确认");
        var dir = Archive(t.Id); RejectLink(dir); var manifest = Path.Combine(dir, "manifest.json"); RejectLink(manifest);
        var files = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(manifest))!;
        if (!files.ContainsKey(Members[0]) || files.Keys.Except(Members).Any()) throw new InvalidDataException("安全副本清单无效");
        foreach (var (name, digest) in files) { var from = Path.Combine(dir, name); RejectLink(from); if (Hash(from) != digest) throw new InvalidDataException("安全副本校验失败，拒绝覆盖"); }
        WriteJson(Marker, t with { Phase = "preparing" }); // interrupted undo must be retried, never trial-booted
        foreach (var name in Members)
        {
            var dest = Path.Combine(paths.DataDir, name); RejectLink(dest);
            if (!files.ContainsKey(name)) { File.Delete(dest); continue; }
            var tmp = Path.Combine(dir, "rollback.tmp"); File.Delete(tmp); Copy(Path.Combine(dir, name), tmp); File.Move(tmp, dest, true);
        }
        WriteJson(Path.Combine(dir, "rolled-back"), t.Id); File.Delete(Marker);
        Console.Error.WriteLine("已还原恢复前的数据库：" + t.Id);
    }
    public BootTrial GuardBoot() => new(this, BeginBoot());
    public sealed class BootTrial(OfflineRestore owner, bool pending) : IDisposable
    {
        public bool Pending { get; private set; } = pending;
        public void Accept() { owner.Accept(); Pending = false; }
        public void Dispose()
        {
            if (!Pending || !owner.Pending || owner.ReadTicket().Phase == "accepted") return;
            SqliteConnection.ClearAllPools(); owner.Rollback();
        }
    }
    private bool BeginBoot()
    {
        if (!Pending) return false;
        var t = ReadTicket();
        if (t.Phase == "accepted") { FinishAccepted(t); return false; }
        if (t.Phase != "trial") { Rollback(); return false; }
        WriteJson(Marker, t with { Phase = "testing" }); return true;
    }
    private void FinishAccepted(Ticket t) { WriteJson(Path.Combine(Archive(t.Id), "accepted"), t.Id); File.Delete(Marker); }
    public void Accept() { var t = ReadTicket(); WriteJson(Marker, t with { Phase = "accepted" }); FinishAccepted(t); }
}
