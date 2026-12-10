using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public class BackupTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    private const string Url = "/api/system/backups";

    [Fact]
    public async Task SnapshotIncludesCommittedWalButNotLaterWritesAndRequiresAdmin()
    {
        using var admin = await factory.LoginAsync();
        using var guest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync(Url, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(Url)).StatusCode);
        using var live = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(factory.DataDir, "snm.db"), Pooling = false }.ToString());
        live.Open();
        using var sql = live.CreateCommand();
        sql.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", sql.ExecuteScalar());
        sql.CommandText = "CREATE TABLE BackupMarker(n INTEGER); INSERT INTO BackupMarker VALUES(17)";
        sql.ExecuteNonQuery();
        using var created = await admin.PostAsync(Url, null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var info = await MasterFactory.DataAsync(created);
        var id = info.GetProperty("id").GetString();
        var path = Url + "/" + id;
        sql.CommandText = "UPDATE BackupMarker SET n=99";
        sql.ExecuteNonQuery();
        Assert.Contains((await MasterFactory.DataAsync(await admin.GetAsync(Url))).EnumerateArray(), x => x.GetProperty("id").GetString() == id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.DeleteAsync(path)).StatusCode);
        using var downloaded = await admin.GetAsync(path);
        Assert.True(downloaded.Headers.CacheControl!.NoStore);
        var copy = Path.Combine(factory.DataDir, "downloaded.db");
        var bytes = await downloaded.Content.ReadAsByteArrayAsync();
        Assert.Equal(info.GetProperty("bytes").GetInt64(), bytes.LongLength);
        await File.WriteAllBytesAsync(copy, bytes);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var check = db.CreateCommand();
        check.CommandText = "PRAGMA quick_check";
        Assert.Equal("ok", check.ExecuteScalar());
        check.CommandText = "SELECT n FROM BackupMarker";
        Assert.Equal(17L, check.ExecuteScalar());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Url + "/snm.db")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(path)).StatusCode);
    }
    [Fact]
    public async Task ScheduledRoutesAreAdminOnlyAndSettingsHaveBounds()
    {
        using var admin = await factory.LoginAsync(); using var guest = factory.CreateClient();
        foreach (var path in new[] { "/scheduled", "/schedule/status", "/scheduled/2026-12-11" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(Url + path)).StatusCode);
        var settings = (await MasterFactory.DataAsync(await admin.GetAsync("/api/settings"))).GetProperty("backup");
        Assert.False(settings.GetProperty("autoEnabled").GetBoolean());
        Assert.Equal(7, settings.GetProperty("keep").GetInt32());
        foreach (var keep in new[] { 0, 31 })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PatchJsonAsync("/api/settings", new { backup = new { keep } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PatchJsonAsync("/api/settings", new { backup = new { hour = 24 } })).StatusCode);
        var saved = await admin.PatchJsonAsync("/api/settings", new { backup = new { keep = 11 } }); saved.EnsureSuccessStatusCode();
        Assert.Equal(11, (await MasterFactory.DataAsync(saved)).GetProperty("backup").GetProperty("keep").GetInt32());
        var store = factory.Services.GetRequiredService<DatabaseBackups>();
        var f = await store.CreateScheduledAsync(new DateOnly(2026, 12, 11), 2, default);
        using var data = await admin.GetAsync(Url + "/scheduled/" + f.Id);
        Assert.True(data.Headers.CacheControl!.NoStore); Assert.Equal(f.Bytes, (await data.Content.ReadAsByteArrayAsync()).LongLength);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Url + "/" + f.Id)).StatusCode);
    }

}
