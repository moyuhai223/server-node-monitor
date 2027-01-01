using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SNM.Master.Api;

namespace SNM.Master.Services;

public sealed record ThemeRevision(string Revision, string Version, DateTime ArchivedUtc, long Bytes);

public sealed partial class ThemeService
{
    private string HistoryDir(string id)
    {
        if (!IdRule.IsMatch(id)) throw ApiException.NotFound();
        return Path.Combine(paths.DataDir, "theme-history", id);
    }

    private static FileInfo[] Revisions(string dir) => !Directory.Exists(dir) ? [] : new DirectoryInfo(dir)
        .EnumerateFiles("*.zip").Where(f => IsRevision(Path.GetFileNameWithoutExtension(f.Name)))
        .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
    private static bool IsRevision(string s) => s.Length == 64 && s.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    public async Task<ThemeRevision[]> HistoryAsync(string id, CancellationToken ct)
    {
        await _mutations.WaitAsync(ct);
        try
        {
            return Revisions(HistoryDir(id)).Select(f =>
            {
                using var zip = ZipFile.OpenRead(f.FullName);
                using var text = new StreamReader(zip.GetEntry("theme.json")!.Open());
                var m = JsonSerializer.Deserialize<ThemeManifest>(text.ReadToEnd(), ManifestJson)!;
                return new ThemeRevision(Path.GetFileNameWithoutExtension(f.Name), m.Version, f.LastWriteTimeUtc, f.Length);
            }).ToArray();
        }
        finally { _mutations.Release(); }
    }

    private void ArchiveTheme(ThemeInfo theme, CancellationToken ct)
    {
        var dir = HistoryDir(theme.Id);
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            if ((File.GetAttributes(theme.Directory) & FileAttributes.ReparsePoint) != 0) throw ApiException.BadRequest("不能归档链接目录");
            long total = 0;
            int count = 0;
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
                var files = Directory.EnumerateFiles(theme.Directory, "*", opts).Where(f => AllowedExtensions.Contains(Path.GetExtension(f)))
                    .Select(f => Path.GetRelativePath(theme.Directory, f).Replace('\\', '/')).Order(StringComparer.Ordinal);
                foreach (var rel in files)
                {
                    ct.ThrowIfCancellationRequested();
                    using var src = File.OpenRead(Path.Combine(theme.Directory, rel));
                    total += src.Length;
                    if (++count > 1000 || total > options.Value.Themes.MaxUploadBytes) throw ApiException.BadRequest("现有主题超过历史包大小限制");
                    var entry = zip.CreateEntry(rel, CompressionLevel.Fastest);
                    entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                }
            }
            string digest;
            using (var stream = File.OpenRead(tmp)) digest = Convert.ToHexStringLower(SHA256.HashData(stream));
            File.Move(tmp, Path.Combine(dir, digest + ".zip"), overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public async Task<ThemeInfo> RestoreRevisionAsync(string id, string revision, CancellationToken ct)
    {
        if (!AllowUploads) throw ApiException.Forbidden("恢复历史主题需要先启用自定义主题");
        if (!IsRevision(revision)) throw ApiException.NotFound();
        await _mutations.WaitAsync(ct);
        try
        {
            var file = Path.Combine(HistoryDir(id), revision + ".zip");
            if (!File.Exists(file)) throw ApiException.NotFound("找不到该主题版本");
            using var input = new MemoryStream(await File.ReadAllBytesAsync(file, ct));
            if (Convert.ToHexStringLower(SHA256.HashData(input)) != revision) throw ApiException.BadRequest("历史包校验失败");
            input.Position = 0;
            return await InstallCoreAsync(input, id, revision, ct);
        }
        finally { _mutations.Release(); }
    }
}
