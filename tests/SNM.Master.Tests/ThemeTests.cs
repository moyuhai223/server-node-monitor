using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public class ThemeTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var w = new StreamWriter(z.CreateEntry(name).Open(), Encoding.UTF8);
                w.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static MultipartFormDataContent Form(byte[] zip)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "file", "theme.zip");
        return form;
    }

    [Fact]
    public async Task InstallActivateServeAndDeleteAUserTheme()
    {
        var auth = await factory.LoginAsync();
        var anon = factory.CreateClient();
        var zip = Zip(("theme.json", """{"id":"test-theme","name":"测试主题","version":"0.1.0","entry":"index.html","sdk":1}"""),
                      ("index.html", "<html><body id=\"t\">test theme</body></html>"), ("style.css", "body{}"));

        var created = await auth.PostAsync("/api/settings/themes", Form(zip));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var dto = await MasterFactory.DataAsync(created);
        Assert.Equal("test-theme", dto.GetProperty("id").GetString());
        Assert.False(dto.GetProperty("builtIn").GetBoolean());

        var list = await MasterFactory.DataAsync(await auth.GetAsync("/api/settings/themes"));
        Assert.Contains(list.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetString() == "test-theme");

        // preview mount
        var preview = await anon.GetAsync("/themes/test-theme/");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Contains("test theme", await preview.Content.ReadAsStringAsync());
        Assert.Equal("test-theme", preview.Headers.GetValues("X-SNM-Theme").Single());
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/themes/test-theme/style.css")).StatusCode);

        // activate -> served at "/"
        (await auth.PatchJsonAsync("/api/settings", new { site = new { theme = "test-theme", themeOptions = "{\"accent\":\"#000\"}" } })).EnsureSuccessStatusCode();
        var root = await anon.GetAsync("/");
        Assert.Equal("test-theme", root.Headers.GetValues("X-SNM-Theme").Single());
        var rootHtml = await root.Content.ReadAsStringAsync();
        Assert.Contains("test theme", rootHtml);
        Assert.Contains("<base href=\"/themes/test-theme/\">", rootHtml);
        // relative assets resolve under the per-theme mount, revalidated by ETag
        var css = await anon.GetAsync("/themes/test-theme/style.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        var etag = css.Headers.ETag!.Tag;
        var again = new HttpRequestMessage(HttpMethod.Get, "/themes/test-theme/style.css");
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await anon.SendAsync(again)).StatusCode);

        // public snapshot carries the theme id and options
        var builder = factory.Services.GetRequiredService<SNM.Master.Runtime.LiveSnapshotBuilder>();
        var site = builder.PublicSnapshot(DateTime.UtcNow).Site;
        Assert.Equal("test-theme", site.Theme);
        Assert.Contains("accent", site.ThemeOptions);

        // delete while active -> falls back to default
        var del = await auth.DeleteAsync("/api/settings/themes/test-theme");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.Equal("default", (await MasterFactory.DataAsync(del)).GetProperty("active").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/themes/test-theme/")).StatusCode);
        Assert.Equal("default", factory.Services.GetRequiredService<ThemeService>().ActiveId);
    }

    private static byte[] Revision(string id, string version) => Zip(
        ("theme.json", JsonSerializer.Serialize(new { id, name = id, version, entry = "index.html" })),
        ("index.html", $"<html><head></head><body>{id} {version}</body></html>"), ("theme.js", version));

    [Theory]
    [InlineData("nodeget")]
    [InlineData("emerald")]
    public async Task UpgradeKeepsIdentityAndMigratesOnlyTheActiveLegacyId(string id)
    {
        var auth = await factory.LoginAsync();
        var anon = factory.CreateClient();
        var service = factory.Services.GetRequiredService<ThemeService>();
        var bundled = service.Get(id);
        var alias = id + "-snm";
        const string opts = "{\"accent\":\"blue\"}";
        try
        {
            (await auth.PostAsync("/api/settings/themes", Form(Revision(alias, "old")))).EnsureSuccessStatusCode();
            (await auth.PatchJsonAsync("/api/settings", new { site = new { theme = alias, themeOptions = opts } })).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Created, (await auth.PostAsync("/api/settings/themes", Form(Revision(id, "one")))).StatusCode);
            Assert.Equal(id, service.ActiveId);
            Assert.Equal(opts, factory.Services.GetRequiredService<SettingsService>().Snapshot.ThemeOptions);
            Assert.Contains(alias + " old", await anon.GetStringAsync($"/themes/{alias}/"));
            Assert.Contains(id + " one", await anon.GetStringAsync("/"));
            using var oldAsset = await anon.GetAsync($"/themes/{id}/theme.js");
            Assert.True(oldAsset.Headers.CacheControl?.NoCache);
            var assetPath = Path.Combine(service.UserDir, id, "theme.js");
            var oldTime = File.GetLastWriteTimeUtc(assetPath);
            Assert.Equal(HttpStatusCode.Created, (await auth.PostAsync("/api/settings/themes", Form(Revision(id, "two")))).StatusCode);
            File.SetLastWriteTimeUtc(assetPath, oldTime); // same filename, length and timestamp
            using var conditional = new HttpRequestMessage(HttpMethod.Get, $"/themes/{id}/theme.js");
            conditional.Headers.IfNoneMatch.Add(oldAsset.Headers.ETag!);
            using var newAsset = await anon.SendAsync(conditional);
            Assert.Equal(HttpStatusCode.OK, newAsset.StatusCode);
            Assert.Equal("two", await newAsset.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.BadRequest, (await auth.PostAsync("/api/settings/themes", Form(Zip(("theme.json", "{"))))).StatusCode);
            // Simulate a stop after saving the previous installation and before promoting the next one.
            Directory.Move(Path.Combine(service.UserDir, id), Path.Combine(service.UserDir, ".previous", id));
            service.Reload();
            Assert.Contains(id + " two", await anon.GetStringAsync("/"));
            Assert.Equal(1, service.All.Count(t => t.Id == id));
            Assert.Equal(bundled is not null, service.Get(id)!.OverridesBuiltIn);
            if (id == "nodeget") Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/themes/nodeget/os-icons.svg")).StatusCode);
            (await auth.DeleteAsync($"/api/settings/themes/{id}")).EnsureSuccessStatusCode();
            Assert.Equal(bundled is null ? ThemeService.DefaultId : id, service.ActiveId);
            Assert.Equal(bundled?.Directory, service.Get(id)?.Directory);
            Assert.True(File.Exists(Path.Combine(service.UserDir, alias, "theme.json")));
            // Uploading another theme must not select it or change the options.
            (await auth.PatchJsonAsync("/api/settings", new { site = new { theme = "minimal" } })).EnsureSuccessStatusCode();
            (await auth.PostAsync("/api/settings/themes", Form(Revision(id, "three")))).EnsureSuccessStatusCode();
            Assert.Equal("minimal", service.ActiveId);
            Assert.Equal(opts, factory.Services.GetRequiredService<SettingsService>().Snapshot.ThemeOptions);
        }
        finally
        {
            await auth.PatchJsonAsync("/api/settings", new { site = new { theme = "default", themeOptions = "" } });
            if (service.Get(id) is { BuiltIn: false }) await auth.DeleteAsync($"/api/settings/themes/{id}");
            await auth.DeleteAsync($"/api/settings/themes/{alias}");
        }
    }

    [Fact]
    public async Task RejectsDangerousOrIncompatiblePackages()
    {
        var auth = await factory.LoginAsync();
        async Task<(HttpStatusCode, string)> Post(byte[] zip)
        {
            var r = await auth.PostAsync("/api/settings/themes", Form(zip));
            var body = await r.Content.ReadFromJsonAsync<JsonElement>();
            return (r.StatusCode, body.GetProperty("message").GetString() ?? "");
        }

        var (s1, m1) = await Post(Zip(("theme.json", """{"id":"evil","name":"x","entry":"index.html"}"""), ("index.html", "<html></html>"), ("../../etc/passwd", "x")));
        Assert.Equal(HttpStatusCode.BadRequest, s1); Assert.Contains("非法路径", m1);

        var (s2, m2) = await Post(Zip(("theme.json", """{"id":"badext","name":"x","entry":"index.html"}"""), ("index.html", "<html></html>"), ("run.exe", "x")));
        Assert.Equal(HttpStatusCode.BadRequest, s2); Assert.Contains("不允许的文件类型", m2);

        var (s3, _) = await Post(Zip(("index.html", "<html></html>")));
        Assert.Equal(HttpStatusCode.BadRequest, s3);

        var (s5, m5) = await Post(Zip(("theme.json", """{"id":"future","name":"x","entry":"index.html","sdk":99}"""), ("index.html", "<html></html>")));
        Assert.Equal(HttpStatusCode.BadRequest, s5); Assert.Contains("SDK", m5);

        var (s6, m6) = await Post(Zip(("theme.json", """{"id":"Bad Id","name":"x","entry":"index.html"}"""), ("index.html", "<html></html>")));
        Assert.Equal(HttpStatusCode.BadRequest, s6); Assert.Contains("id", m6);

        // built-in themes cannot be deleted, unknown ones are 404
        Assert.Equal(HttpStatusCode.BadRequest, (await auth.DeleteAsync("/api/settings/themes/default")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await auth.DeleteAsync("/api/settings/themes/nope")).StatusCode);
        // anonymous management is rejected
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/settings/themes")).StatusCode);
    }

    [Fact]
    public async Task ThemeFilesCannotEscapeTheThemeDirectory()
    {
        var anon = factory.CreateClient();
        foreach (var path in new[] { "/themes/default/../../appsettings.json", "/themes/default/%2e%2e/%2e%2e/appsettings.json", "/../appsettings.json", "/themes/default/theme.json.bak" })
        {
            var r = await anon.GetAsync(path);
            Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
        }
        // reserved prefixes are never treated as theme files
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task UnknownThemeSettingFallsBackToDefault()
    {
        var auth = await factory.LoginAsync();
        (await auth.PatchJsonAsync("/api/settings", new { site = new { theme = "does-not-exist" } })).EnsureSuccessStatusCode();
        Assert.Equal("default", factory.Services.GetRequiredService<ThemeService>().ActiveId);
        var bad = await auth.PatchJsonAsync("/api/settings", new { site = new { themeOptions = "not json" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        (await auth.PatchJsonAsync("/api/settings", new { site = new { theme = "default" } })).EnsureSuccessStatusCode();
    }
    [Fact]
    public async Task HistoryKeepsFiveDistinctRevisionsAndRollsBackSameVersionWithoutChangingOptions()
    {
        const string id = "history-sample", url = "/api/settings/themes", opts = "{\"accent\":\"red\"}";
        var history = $"{url}/{id}/history";
        using var admin = await factory.LoginAsync();
        using var guest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(history)).StatusCode);
        async Task Upload(int n)
        {
            using var form = Form(Zip(("theme.json", """{"id":"history-sample","name":"History","version":"1.0.0"}"""), ("index.html", $"<html><body>sample-{n}</body></html>"), ("theme.js", $"asset-{n}")));
            (await admin.PostAsync(url, form)).EnsureSuccessStatusCode();
        }
        await Upload(0);
        (await admin.PatchJsonAsync("/api/settings", new { site = new { theme = id, themeOptions = opts } })).EnsureSuccessStatusCode();
        try
        {
            for (var i = 1; i <= 7; i++) await Upload(i);
            var rows = (await MasterFactory.DataAsync(await admin.GetAsync(history))).EnumerateArray().ToArray();
            Assert.Equal(5, rows.Length);
            Assert.Equal(5, rows.Select(r => r.GetProperty("revision").GetString()).Distinct().Count());
            Assert.All(rows, r => Assert.Equal("1.0.0", r.GetProperty("version").GetString()));
            var rev = rows[0].GetProperty("revision").GetString();
            var restore = $"{history}/{rev}/restore";
            Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync(restore, null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"{history}/unknown/restore", null)).StatusCode);
            var asset = $"/themes/{id}/theme.js";
            using var old = await guest.GetAsync(asset);
            Assert.Contains("asset-7", await old.Content.ReadAsStringAsync());
            (await admin.PostAsync(restore, null)).EnsureSuccessStatusCode();
            using var req = new HttpRequestMessage(HttpMethod.Get, asset);
            req.Headers.IfNoneMatch.Add(old.Headers.ETag!);
            using var fresh = await guest.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
            Assert.Contains("asset-6", await fresh.Content.ReadAsStringAsync());
            Assert.NotEqual(old.Headers.ETag, fresh.Headers.ETag);
            Assert.Contains("sample-6", await guest.GetStringAsync("/"));
            Assert.Equal(opts, factory.Services.GetRequiredService<SettingsService>().Snapshot.ThemeOptions);
            var after = (await MasterFactory.DataAsync(await admin.GetAsync(history))).EnumerateArray().ToArray();
            Assert.Equal(5, after.Length);
            Assert.DoesNotContain(after, r => r.GetProperty("revision").GetString() == rev);
            var redo = after[0].GetProperty("revision").GetString();
            (await admin.PostAsync($"{history}/{redo}/restore", null)).EnsureSuccessStatusCode();
            Assert.Contains("sample-7", await guest.GetStringAsync("/"));
        }
        finally { await admin.DeleteAsync($"{url}/{id}"); }
    }

}
