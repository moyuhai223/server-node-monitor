using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using SNM.Master.Alerting;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class NotificationOutboxTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"snm-outbox-{Guid.NewGuid():N}.db");
    private Factory _factory = null!;
    private readonly Capture _handler = new();
    private NotificationDispatcher Create() => new(_factory, new HttpFactory(_handler),
        new SettingsService(_factory, NullLogger<SettingsService>.Instance), NullLogger<NotificationDispatcher>.Instance);
    public async Task InitializeAsync()
    {
        _factory = new Factory(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options);
        await using var db = _factory.CreateDbContext(); await db.Database.MigrateAsync();
    }
    public Task DisposeAsync() { File.Delete(_file); return Task.CompletedTask; }
    private async Task<int> Channel(string host, bool enabled = true)
    {
        await using var db = _factory.CreateDbContext();
        var c = new NotificationChannel { Name = host, Type = "webhook", Enabled = enabled,
            ConfigJson = JsonSerializer.Serialize(new { url = $"https://{host}/", secret = "fixture-signing-key" }) };
        db.Add(c); await db.SaveChangesAsync(); return c.Id;
    }
    private async Task<long> Queue(NotificationDispatcher dispatcher, bool commit = true)
    {
        await using var db = _factory.CreateDbContext(); await using var tx = await db.Database.BeginTransactionAsync();
        var ev = new AlertEvent { NodeName = "fixture", Title = "incident", Rule = 1, Severity = 2, Status = 1, StartedAt = DateTime.UtcNow };
        db.Add(ev); await db.SaveChangesAsync();
        await dispatcher.StageAsync(db, new(ev, DeliveryKind.Firing, new Node { AgentKey = "MUST-NOT-PERSIST", PublicName = "fixture" }), default);
        await db.SaveChangesAsync(); if (commit) await tx.CommitAsync(); return ev.Id;
    }
    private static async Task Pump(NotificationDispatcher d) { await d.PumpAsync(DateTime.UtcNow, default); await d.WaitForInFlightAsync(); }

    [Fact]
    public async Task PendingSurvivesRecreationAndPayloadDoesNotContainCredentials()
    {
        await Channel("fast.invalid"); await Queue(Create());
        await using (var db = _factory.CreateDbContext())
        {
            var row = await db.NotificationOutbox.SingleAsync();
            Assert.DoesNotContain("MUST-NOT-PERSIST", row.Payload); Assert.DoesNotContain("fixture-signing-key", row.Payload);
        }
        await Pump(Create());
        await using var check = _factory.CreateDbContext(); Assert.Empty(await check.NotificationOutbox.ToListAsync());
        Assert.True((await check.NotificationDeliveries.SingleAsync()).Ok); Assert.Single(_handler.Requests);
    }
    [Fact]
    public async Task EventAndPendingWorkRollbackTogether()
    {
        await Channel("fast.invalid"); await Queue(Create(), false);
        await using var db = _factory.CreateDbContext(); Assert.Empty(await db.NotificationOutbox.ToListAsync()); Assert.Empty(await db.AlertEvents.ToListAsync());
    }
    [Fact]
    public async Task SlowChannelDoesNotBlockNextJobOnHealthyChannel()
    {
        await Channel("slow.invalid"); await Channel("fast.invalid"); var d = Create(); await Queue(d);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await d.PumpAsync(DateTime.UtcNow, stop.Token);
            await Eventually(() => _handler.Requests.Count(x => x.Host == "fast.invalid") == 1);
            await Queue(d); // slow request is still in flight
            for (var i = 0; i < 80 && _handler.Requests.Count(x => x.Host == "fast.invalid") < 2; i++)
            { await d.PumpAsync(DateTime.UtcNow, stop.Token); await Task.Delay(20); }
            Assert.Equal(2, _handler.Requests.Count(x => x.Host == "fast.invalid"));
            Assert.Equal(1, _handler.Requests.Count(x => x.Host == "slow.invalid"));
        }
        finally { stop.Cancel(); await d.WaitForInFlightAsync(); }
        await using var db = _factory.CreateDbContext(); Assert.Equal(2, await db.NotificationOutbox.CountAsync());
    }
    [Fact]
    public async Task RetryIsScheduledDurablyAndKeepsDeliveryIdentity()
    {
        await Channel("failure.invalid"); var d = Create(); await Queue(d); await Pump(d);
        await using (var db = _factory.CreateDbContext())
        {
            var row = await db.NotificationOutbox.SingleAsync(); Assert.Equal(1, row.Attempts); Assert.True(row.NextAttemptAt > DateTime.UtcNow);
        }
        await Pump(Create()); Assert.Single(_handler.Requests);
        await Queue(d); await Pump(d); Assert.Equal(2, _handler.Requests.Count); // unrelated incident is not blocked by retry delay
        _handler.Fail = false;
        await using (var db = _factory.CreateDbContext()) { await db.NotificationOutbox.ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))); }
        var restarted = Create(); await Pump(restarted); await Pump(restarted);
        var sent = _handler.Requests.ToArray(); Assert.Equal(sent[0].Delivery, sent[2].Delivery); Assert.Equal(sent[1].Delivery, sent[3].Delivery);
        await using var check = _factory.CreateDbContext(); Assert.Empty(await check.NotificationOutbox.ToListAsync());
    }
    [Fact]
    public async Task RecoveryCannotOvertakePendingFiringForSameIncident()
    {
        await Channel("fast.invalid"); var d = Create(); var id = await Queue(d);
        await using (var db = _factory.CreateDbContext())
        {
            var ev = await db.AlertEvents.FindAsync(id); ev!.Status = 2; ev.ResolvedAt = DateTime.UtcNow;
            await d.StageAsync(db, new(ev, DeliveryKind.Recovery, null), default); await db.SaveChangesAsync();
        }
        await Pump(d); Assert.Single(_handler.Requests); Assert.Equal("alert.firing", _handler.Requests.Single().Event);
        await Pump(d); Assert.Equal("alert.resolved", _handler.Requests.Last().Event);
    }
    [Fact]
    public async Task DisabledAndDeletedChannelsDoNotDeliver()
    {
        var id = await Channel("fast.invalid"); var d = Create(); await Queue(d);
        await using (var db = _factory.CreateDbContext()) { await db.NotificationChannels.ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false)); }
        await Pump(d); Assert.Empty(_handler.Requests);
        await using (var db = _factory.CreateDbContext()) { await db.NotificationChannels.Where(x => x.Id == id).ExecuteDeleteAsync(); Assert.Empty(await db.NotificationOutbox.ToListAsync()); }
    }
    [Fact]
    public async Task ConcurrencyIsBoundedAndShutdownRetainsUnfinishedJobs()
    {
        for (var i = 0; i < 12; i++) await Channel($"slow{i}.invalid");
        var d = Create(); await Queue(d); using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await d.PumpAsync(DateTime.UtcNow, stop.Token); await Eventually(() => _handler.Requests.Count == 8); await d.PumpAsync(DateTime.UtcNow, stop.Token); Assert.Equal(8, _handler.Requests.Count); }
        finally { stop.Cancel(); await d.WaitForInFlightAsync(); }
        await using var db = _factory.CreateDbContext(); Assert.Equal(12, await db.NotificationOutbox.CountAsync());
    }
    [Fact]
    public async Task ExhaustedRetriesAreRetainedWithoutFurtherSends()
    {
        await Channel("failure.invalid"); var d = Create(); d.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]; await Queue(d);
        for (var i = 0; i < 5; i++) await Pump(d);
        // 1 initial attempt + 3 retries (every delay slot in RetryDelays is used) = 4 total sends.
        Assert.Equal(4, _handler.Requests.Count);
        await using var db = _factory.CreateDbContext(); Assert.Equal(2, (await db.NotificationOutbox.SingleAsync()).Status); Assert.Equal(4, await db.NotificationDeliveries.CountAsync());
    }
    [Fact]
    public async Task MigrationFromPreviousReleasePreservesExistingData()
    {
        await using var db = _factory.CreateDbContext(); var migrator = db.GetService<IMigrator>();
        db.Nodes.Add(new Node { PublicName = "existing-node", AgentKey = "existing-key" }); await db.SaveChangesAsync();
        await migrator.MigrateAsync("20260909053509_InitialCreate");
        await db.Database.MigrateAsync(); Assert.Equal("existing-node", (await db.Nodes.SingleAsync()).PublicName);
        Assert.Empty(await db.NotificationOutbox.ToListAsync()); Assert.False(db.Database.HasPendingModelChanges());
    }
    [Fact]
    public async Task MalformedPersistedPayloadIsQuarantinedWithoutSending()
    {
        await Channel("fast.invalid"); var d = Create(); await Queue(d);
        await using (var db = _factory.CreateDbContext()) { await db.NotificationOutbox.ExecuteUpdateAsync(s => s.SetProperty(x => x.Payload, "{")); }
        await Pump(d); await Pump(d); Assert.Empty(_handler.Requests);
        await using var check = _factory.CreateDbContext(); Assert.Equal(2, (await check.NotificationOutbox.SingleAsync()).Status);
        Assert.False((await check.NotificationDeliveries.SingleAsync()).Ok);
    }
    [Fact]
    public async Task CommitFailureAfterSuccessfulHttpRetainsSameDeliveryId()
    {
        await Channel("fast.invalid"); await Queue(Create());
        _factory = new Factory(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={_file};Pooling=False")
            .AddInterceptors(new FailDeliverySave()).Options);
        await Pump(Create());
        await using (var db = _factory.CreateDbContext())
        { Assert.Equal(0, (await db.NotificationOutbox.SingleAsync()).Attempts); Assert.Empty(await db.NotificationDeliveries.ToListAsync()); }
        await Pump(Create());
        Assert.Equal(2, _handler.Requests.Count); Assert.Single(_handler.Requests.Select(r => r.Delivery).Distinct());
        await using var check = _factory.CreateDbContext(); Assert.Empty(await check.NotificationOutbox.ToListAsync());
    }
    private sealed class FailDeliverySave : SaveChangesInterceptor
    {
        private bool _failed;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!_failed && e.Context!.ChangeTracker.Entries<NotificationDelivery>().Any())
            { _failed = true; throw new IOException("fixture: failure after HTTP and before outbox commit"); }
            return ValueTask.FromResult(result);
        }
    }
    private async Task<(int NodeId, long EventId)> QueueMaintenanceFixture(NotificationDispatcher d, bool maintenance)
    {
        await using var db = _factory.CreateDbContext();
        var node = new Node { PublicName = "maintenance-fixture", AgentKey = "fixture-key", MaintenanceUntilUtc = maintenance ? DateTime.UtcNow.AddHours(1) : null };
        db.Nodes.Add(node); await db.SaveChangesAsync();
        var ev = new AlertEvent { NodeId = node.Id, NodeName = node.PublicName, Title = "maintenance event", Rule = 1, Severity = 2, Status = 1, StartedAt = DateTime.UtcNow };
        db.AlertEvents.Add(ev); await db.SaveChangesAsync();
        await d.StageAsync(db, new(ev, DeliveryKind.Firing, null), default); await db.SaveChangesAsync();
        return (node.Id, ev.Id);
    }
    [Fact]
    public async Task MaintenanceRejectsEnqueueUsingPersistedNodeState()
    {
        await Channel("fast.invalid"); var d = Create(); await QueueMaintenanceFixture(d, true);
        await using var db = _factory.CreateDbContext(); Assert.Empty(await db.NotificationOutbox.ToListAsync());
    }
    [Fact]
    public async Task DeliveryPreflightSuppressesMaintenanceButAllowsNewWorkAfterExpiry()
    {
        await Channel("fast.invalid"); var d = Create(); var (nodeId, eventId) = await QueueMaintenanceFixture(d, false);
        await using (var db = _factory.CreateDbContext())
            await db.Nodes.Where(n => n.Id == nodeId).ExecuteUpdateAsync(s => s.SetProperty(n => n.MaintenanceUntilUtc, DateTime.UtcNow.AddHours(1)));
        await Pump(d); Assert.Empty(_handler.Requests);
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Equal(3, (await db.NotificationOutbox.SingleAsync()).Status);
            await db.Nodes.Where(n => n.Id == nodeId).ExecuteUpdateAsync(s => s.SetProperty(n => n.MaintenanceUntilUtc, DateTime.UtcNow.AddSeconds(-1)));
            var ev = (await db.AlertEvents.FindAsync(eventId))!;
            await d.StageAsync(db, new(ev, DeliveryKind.Firing, null), default); await db.SaveChangesAsync();
        }
        await Pump(d); Assert.Single(_handler.Requests);
    }
    [Fact]
    public async Task InFlightFailureCannotResurrectMaintenanceSuppressedWork()
    {
        await Channel("slow-failure.invalid"); _handler.SlowRelease = new(TaskCreationOptions.RunContinuationsAsynchronously); _handler.FailSlow = true;
        var d = Create(); await QueueMaintenanceFixture(d, false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await d.PumpAsync(DateTime.UtcNow, stop.Token); await Eventually(() => _handler.Requests.Count == 1);
            await using (var db = _factory.CreateDbContext()) await db.NotificationOutbox.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, 3));
            _handler.SlowRelease.SetResult(); await d.WaitForInFlightAsync();
            await using var check = _factory.CreateDbContext(); Assert.Equal(3, (await check.NotificationOutbox.SingleAsync()).Status);
            await Pump(d); Assert.Single(_handler.Requests);
        }
        finally { stop.Cancel(); await d.WaitForInFlightAsync(); }
    }
    private static async Task Eventually(Func<bool> test)
    { for (var i = 0; i < 100 && !test(); i++) await Task.Delay(20); Assert.True(test()); }
    private sealed class Factory(DbContextOptions<SnmDbContext> opts) : IDbContextFactory<SnmDbContext>
    { public SnmDbContext CreateDbContext() => new(opts); }
    private sealed class HttpFactory(Capture handler) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Capture : HttpMessageHandler
    {
        public bool Fail = true;
        public bool FailSlow;
        public TaskCompletionSource? SlowRelease;
        public ConcurrentQueue<(string Host, string Delivery, string Event)> Requests = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var host = r.RequestUri!.Host;
            Requests.Enqueue((host, r.Headers.GetValues("X-SNM-Delivery").Single(), r.Headers.GetValues("X-SNM-Event").Single()));
            if (host.StartsWith("slow")) { if (SlowRelease is null) await Task.Delay(Timeout.Infinite, ct); else await SlowRelease.Task.WaitAsync(ct); }
            return new HttpResponseMessage(Fail && (host == "failure.invalid" || host.StartsWith("slow") && FailSlow) ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent("ok") };
        }
    }
}
