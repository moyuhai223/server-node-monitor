using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SNM.Contracts;
using SNM.Master.Alerting;
using SNM.Master.Background;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Options;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class BackupScheduleTests : IAsyncLifetime
{
    private readonly DataPaths _paths = new(Path.Combine(Path.GetTempPath(), "snm-schedule-" + Guid.NewGuid().ToString("N")));
    private Factory _db = null!;
    private DatabaseBackups _files = null!;
    private SettingsService _settings = null!;
    private readonly FakeHttp _http = new();
    private NotificationDispatcher _dispatch = null!;
    private static readonly DateTime Before = new(2026, 12, 10, 18, 59, 0, DateTimeKind.Utc); // 02:59 in Shanghai
    private BackupSchedulerService Worker() => new(_files, _settings, _db, _dispatch,
        new NodeRegistry(_db, _settings, NullLogger<NodeRegistry>.Instance), NullLogger<BackupSchedulerService>.Instance);
    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_paths.BackupsDir);
        _db = new(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={_paths.DbPath};Pooling=False").Options);
        await using var db = _db.CreateDbContext(); await db.Database.MigrateAsync();
        _files = new(_paths);
        _settings = new(_db, NullLogger<SettingsService>.Instance);
        await _settings.InitializeAsync(new SnmOptions { TimeZone = "Asia/Shanghai" }, default);
        _dispatch = new(_db, _http, _settings, NullLogger<NotificationDispatcher>.Instance);
    }
    public Task DisposeAsync() { Directory.Delete(_paths.DataDir, true); return Task.CompletedTask; }
    private async Task Enable() => Assert.Empty(await _settings.UpdateAsync(new Dictionary<string, System.Text.Json.JsonElement>
        { ["backup.autoEnabled"] = SettingsService.J(true), ["backup.keep"] = SettingsService.J(1) }));

    [Fact]
    public async Task LocalDayIsIdempotentAcrossRestartAndOnlyScheduledSnapshotsRotate()
    {
        using var worker = Worker();
        var manual = await _files.CreateAsync(default);
        await worker.RunDueAsync(Before.AddHours(1), default); Assert.Empty(_files.List(true));
        await Enable();
        await worker.RunDueAsync(Before, default); Assert.Empty(_files.List(true));
        var due = Before.AddMinutes(1);
        await Task.WhenAll(worker.RunDueAsync(due, default), worker.RunDueAsync(due, default));
        var first = Assert.Single(_files.List(true)); Assert.Equal("2026-12-11", first.Id);
        using var restart = Worker();
        await restart.RunDueAsync(due.AddHours(2), default);
        Assert.Equal(due, (await restart.StatusAsync(default)).LastSuccessUtc);
        await restart.RunDueAsync(due.AddDays(3), default); // no burst of missed older snapshots
        Assert.Equal("2026-12-14", Assert.Single(_files.List(true)).Id);
        Assert.Equal(manual.Id, Assert.Single(_files.List()).Id);
    }

    [Fact]
    public async Task FailureAndRecoveryAreDurableAndReachBothTransportsOnlyOnce()
    {
        await Enable();
        await using var db = _db.CreateDbContext();
        db.NotificationChannels.AddRange(
            new NotificationChannel { Type="telegram", Name="tg", ConfigJson="""{"botToken":"fixture","chatId":"fixture"}""", RuleMask=1 << AlertRule.BackupFailure },
            new NotificationChannel { Type="webhook", Name="web", ConfigJson="""{"url":"https://fixture.invalid/"}""" },
            new NotificationChannel { Type="webhook", Name="offline only", ConfigJson="{}", RuleMask=1 << AlertRule.Offline });
        await db.SaveChangesAsync();
        var dir = Path.Combine(_paths.BackupsDir, "scheduled"); await File.WriteAllTextAsync(dir, "blocks backup creation");
        var due = Before.AddMinutes(1);
        using var worker = Worker(); await worker.RunDueAsync(due, default);
        Assert.Equal(due.AddMinutes(30), (await worker.StatusAsync(default)).RetryUtc);
        using var restarted = Worker(); await restarted.RunDueAsync(due.AddMinutes(15), default);
        Assert.Equal(due, (await restarted.StatusAsync(default)).LastAttemptUtc);
        await restarted.RunDueAsync(due.AddMinutes(30), default);
        Assert.Single(await db.AlertEvents.ToListAsync()); Assert.Equal(2, await db.NotificationOutbox.CountAsync());
        File.Delete(dir);
        await restarted.RunDueAsync(due.AddHours(1), default); await restarted.RunDueAsync(due.AddHours(2), default);
        var ev = await db.AlertEvents.AsNoTracking().SingleAsync(); Assert.Equal(AlertEventStatus.Resolved, ev.Status);
        Assert.Null((await restarted.StatusAsync(default)).LastError);
        Assert.Equal(2, await db.NotificationOutbox.CountAsync(r => r.Kind == DeliveryKind.Recovery));
        for (var i = 0; i < 2; i++) { await _dispatch.PumpAsync(DateTime.UtcNow.AddSeconds(1), default); await _dispatch.WaitForInFlightAsync(); }
        Assert.Equal(4, await db.NotificationDeliveries.CountAsync(r => r.Ok));
        Assert.Equal(2, _http.Hosts.Count(h => h == "api.telegram.org"));
        Assert.Equal(2, _http.Hosts.Count(h => h == "fixture.invalid"));
    }

    [Fact]
    public async Task RepeatedAndSkippedLocalHoursDoNotSkipOrDuplicateTheDaysSnapshot()
    {
        await Enable();
        await _settings.UpdateAsync(new Dictionary<string, System.Text.Json.JsonElement> {
            ["site.timeZone"] = SettingsService.J("America/New_York"), ["backup.hour"] = SettingsService.J(2) });
        using var worker = Worker();
        var spring = new DateTime(2026, 3, 8, 7, 0, 0, DateTimeKind.Utc); // jumps from 01:59 to 03:00
        await worker.RunDueAsync(spring.AddMinutes(-1), default); Assert.Empty(_files.List(true));
        await worker.RunDueAsync(spring, default); Assert.Equal("2026-03-08", Assert.Single(_files.List(true)).Id);
        await _settings.UpdateAsync(new Dictionary<string, System.Text.Json.JsonElement> { ["backup.hour"] = SettingsService.J(1) });
        var fall = new DateTime(2026, 11, 1, 5, 0, 0, DateTimeKind.Utc); // first 01:00
        await worker.RunDueAsync(fall, default); await worker.RunDueAsync(fall.AddHours(1), default);
        Assert.Equal(fall, (await worker.StatusAsync(default)).LastAttemptUtc);
        Assert.Equal("2026-11-01", Assert.Single(_files.List(true)).Id);
    }

    [Fact]
    public async Task InvalidSnapshotDoesNotPruneGoodCopiesAndPublishedSnapshotCanBeReconciled()
    {
        await Enable();
        var yesterday = await _files.CreateScheduledAsync(new DateOnly(2026, 12, 10), 1, default);
        var today = new DateOnly(2026, 12, 11);
        var path = Path.Combine(_paths.BackupsDir, "scheduled", "2026-12-11.db");
        await File.WriteAllTextAsync(path, "not sqlite");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => _files.CreateScheduledAsync(today, 1, default));
        using (var good = _files.Open(yesterday.Id, true)) Assert.Equal(yesterday.Bytes, good.Length);
        File.Delete(path);
        var published = await _files.CreateScheduledAsync(today, 1, default); // crash before recording success
        using var worker = Worker(); await worker.RunDueAsync(Before.AddMinutes(1), default);
        Assert.Equal(published, Assert.Single(_files.List(true)));
        Assert.Equal(published.Id, (await worker.StatusAsync(default)).CompletedDay);
    }

    [Fact]
    public async Task LateFailureRetriesAfterMidnightWithoutConsumingNextDaysRun()
    {
        await Enable();
        await _settings.UpdateAsync(new Dictionary<string, System.Text.Json.JsonElement> { ["backup.hour"] = SettingsService.J(23) });
        using var worker = Worker();
        var late = new DateTime(2026, 12, 10, 15, 45, 0, DateTimeKind.Utc); // local 23:45
        var path = Path.Combine(_paths.BackupsDir, "scheduled"); await File.WriteAllTextAsync(path, "blocked");
        await worker.RunDueAsync(late, default); File.Delete(path);
        await worker.RunDueAsync(late.AddMinutes(30), default);
        Assert.Equal("2026-12-10", Assert.Single(_files.List(true)).Id);
        await worker.RunDueAsync(late.AddDays(1), default);
        Assert.Equal("2026-12-11", Assert.Single(_files.List(true)).Id);
    }

    private sealed class Factory(DbContextOptions<SnmDbContext> opts) : IDbContextFactory<SnmDbContext>
    { public SnmDbContext CreateDbContext() => new(opts); }
    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public readonly System.Collections.Concurrent.ConcurrentBag<string> Hosts = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") });
        }
    }
}
