using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Alerting;
using SNM.Master.Background;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class P1HardeningReliabilityTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    private static async Task<HttpClient> LoginIsolatedAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { username = MasterFactory.AdminUser, password = MasterFactory.AdminPassword });
        resp.EnsureSuccessStatusCode();
        var data = await MasterFactory.DataAsync(resp);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.GetProperty("accessToken").GetString()!);
        return client;
    }

    // ------------------------------------------------------------------ P1-7: AlertEngine State Machine & Live LastSeenAt

    [Fact]
    public async Task AlertEngine_OfflineHighCpuNode_DoesNotEmitFalseCpuRecovery()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var nodes = app.Services.GetRequiredService<NodeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var engine = app.Services.GetRequiredService<AlertEngine>();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();

        await engine.StopAsync(default);
        await settings.UpdateAsync(new Dictionary<string, JsonElement>
        {
            ["alert.cpuSustainMin"] = SettingsService.J(1),
            ["alert.cpuPct"] = SettingsService.J(80),
        });

        var created = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"cpu-crash-node"}""").RootElement, default);
        var rt = registry.Get(created.Id)!;
        var now = DateTime.UtcNow;

        lock (rt.Sync)
        {
            rt.Status = NodeStatus.Online;
            rt.LastSeenAt = now;
            rt.Meta.FirstSeenAt = now.AddMinutes(-10);
            for (var i = 0; i < 12; i++)
                rt.History.Add(new LivePoint(LiveSnapshotBuilder.UnixMs(now.AddSeconds(-30 + i * 2)), 950, 200, 0, 0));
        }

        var eval = typeof(AlertEngine).GetMethod("EvaluateNodeAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var snap = settings.Snapshot;
        for (var i = 0; i < 6; i++)
            await (Task)eval.Invoke(engine, [rt, snap, now, CancellationToken.None])!;

        Assert.Contains(engine.Firing(rt.Id), f => f.Rule == AlertRule.CpuHigh);

        // Node crashes and goes offline: even after 15 ticks, CpuHigh must NOT falsely resolve as "CPU recovered".
        lock (rt.Sync) { rt.Status = NodeStatus.Offline; }
        for (var i = 0; i < 15; i++)
            await (Task)eval.Invoke(engine, [rt, snap, now.AddSeconds(10 * (i + 1)), CancellationToken.None])!;

        Assert.Contains(engine.Firing(rt.Id), f => f.Rule == AlertRule.CpuHigh);
        await using var db = await dbFactory.CreateDbContextAsync();
        var cpuEvents = await db.AlertEvents.Where(e => e.NodeId == rt.Id && e.Rule == AlertRule.CpuHigh).ToListAsync();
        Assert.Single(cpuEvents);
        Assert.Equal(AlertEventStatus.Firing, cpuEvents[0].Status);
    }

    [Fact]
    public async Task AlertEngine_DisabledNodeAndZeroedTrafficLimit_SilentlyCloseFiringAlerts()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var nodes = app.Services.GetRequiredService<NodeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var engine = app.Services.GetRequiredService<AlertEngine>();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();

        await engine.StopAsync(default);
        var created = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"traffic-close-node","traffic":{"limitBytes":1000}}""").RootElement, default);
        var rt = registry.Get(created.Id)!;
        var now = DateTime.UtcNow;

        lock (rt.Sync)
        {
            rt.Status = NodeStatus.Online;
            rt.LastSeenAt = now;
            rt.Traffic.PerRx = 1200;
            rt.Traffic.PerTx = 0;
        }

        var eval = typeof(AlertEngine).GetMethod("EvaluateNodeAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)eval.Invoke(engine, [rt, settings.Snapshot, now, CancellationToken.None])!;
        Assert.Contains(engine.Firing(rt.Id), f => f.Rule == AlertRule.TrafficExceeded);

        // Clearing traffic limit must silently close both TrafficWarn and TrafficExceeded.
        await nodes.UpdateAsync(rt.Id, JsonDocument.Parse("""{"traffic":{"limitBytes":0}}""").RootElement, default);
        await (Task)eval.Invoke(engine, [rt, settings.Snapshot, now.AddSeconds(10), CancellationToken.None])!;
        Assert.DoesNotContain(engine.Firing(rt.Id), f => f.Rule is AlertRule.TrafficWarn or AlertRule.TrafficExceeded);

        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.All(await db.AlertEvents.Where(e => e.NodeId == rt.Id).ToListAsync(),
            e => Assert.Equal(AlertEventStatus.Resolved, e.Status));
    }

    [Fact]
    public void AlertTexts_Firing_UsesLiveLastSeenAtOverride()
    {
        var stale = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var fresh = new DateTime(2026, 12, 15, 8, 30, 0, DateTimeKind.Utc);
        var node = new Node { PublicName = "n1", LastSeenAt = stale };
        var (_, msg) = AlertTexts.Firing(AlertRule.Offline, node, 45, 30, "", TimeZoneInfo.Utc, fresh.AddSeconds(45), null, fresh);
        Assert.Contains("2026-12-15 08:30:00", msg);
        Assert.DoesNotContain("2026-12-01", msg);
    }

    // ------------------------------------------------------------------ P1-8: Offline Billing Period Rollover

    [Fact]
    public async Task AlertEngine_OfflineEnabledNode_RollsOverStaleBillingPeriod()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var nodes = app.Services.GetRequiredService<NodeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var engine = app.Services.GetRequiredService<AlertEngine>();
        var settings = app.Services.GetRequiredService<SettingsService>();

        await engine.StopAsync(default);
        var created = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"offline-rollover-node","traffic":{"limitBytes":1000,"resetDay":1}}""").RootElement, default);
        var rt = registry.Get(created.Id)!;
        var now = DateTime.UtcNow;
        var today = BillingPeriod.LocalToday(now, BillingPeriod.ResolveTimeZone(null, settings.Snapshot.TimeZoneId));
        var oldPeriodStart = BillingPeriod.PeriodStart(today, 1).AddMonths(-1);
        var expectedStart = BillingPeriod.PeriodStart(today, 1);

        lock (rt.Sync)
        {
            rt.Status = NodeStatus.Offline;
            rt.Traffic.PeriodStart = oldPeriodStart;
            rt.Traffic.PeriodEnd = BillingPeriod.PeriodEnd(oldPeriodStart, 1);
            rt.Traffic.PerRx = 9999;
            rt.Traffic.PerTx = 1111;
        }

        var eval = typeof(AlertEngine).GetMethod("EvaluateNodeAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)eval.Invoke(engine, [rt, settings.Snapshot, now, CancellationToken.None])!;

        lock (rt.Sync)
        {
            Assert.Equal(expectedStart, rt.Traffic.PeriodStart);
            Assert.Equal(0, rt.Traffic.PerRx);
            Assert.Equal(0, rt.Traffic.PerTx);
            Assert.Single(rt.Traffic.PendingClosed);
            Assert.Equal(oldPeriodStart, rt.Traffic.PendingClosed[0].PeriodStart);
            Assert.Equal(9999, rt.Traffic.PendingClosed[0].Rx);
        }
    }

    // ------------------------------------------------------------------ P1-9: Indexes, Batched Metrics1m, Bounded Alerts, Backup Timeout

    [Fact]
    public async Task Database_ContainsAllFourP1Indexes_AndHasNoPendingModelChanges()
    {
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.False(db.Database.HasPendingModelChanges());

        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index'";
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));

        Assert.Contains("IX_TrafficDaily_Date", names);
        Assert.Contains("IX_TrafficMonthly_PeriodStart", names);
        Assert.Contains("IX_NotificationOutbox_Status_CreatedAt", names);
        Assert.Contains("IX_AlertEvents_Status_StartedAt", names);
    }

    [Fact]
    public async Task MinuteFlushService_BatchedMetrics1mUpsert_HandlesMultiChunkAndConflictMerge()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var nodes = app.Services.GetRequiredService<NodeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var flush = app.Services.GetRequiredService<MinuteFlushService>();
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();

        var created = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"batch-flush-node"}""").RootElement, default);
        var rt = registry.Get(created.Id)!;
        var baseTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60 - 7200;

        // Enqueue 60 buckets (> 48-row chunk size) to exercise multi-chunk INSERT.
        for (var i = 0; i < 60; i++)
        {
            rt.FlushQueue.Enqueue(new Metric1m
            {
                NodeId = rt.Id, Ts = baseTs + i * 60, Samples = 2, CpuAvg = 100, CpuMax = 150,
                MemUsedAvgMb = 500, MemUsedMaxMb = 600, SwapUsedAvgMb = 10, DiskUsedMb = 1000, DiskTotalMb = 2000,
                RxBpsAvg = 1000, RxBpsMax = 2000, TxBpsAvg = 500, TxBpsMax = 800, RxBytes = 100, TxBytes = 50,
                Load1Avg = 50, Load1Max = 70,
            });
        }
        await flush.FlushAsync(DateTime.UtcNow, includeOpenBuckets: false, default);

        // Enqueue a conflicting row on the first bucket to verify ON CONFLICT weighted merge.
        rt.FlushQueue.Enqueue(new Metric1m
        {
            NodeId = rt.Id, Ts = baseTs, Samples = 2, CpuAvg = 300, CpuMax = 400,
            MemUsedAvgMb = 700, MemUsedMaxMb = 900, SwapUsedAvgMb = 30, DiskUsedMb = 1100, DiskTotalMb = 2000,
            RxBpsAvg = 3000, RxBpsMax = 5000, TxBpsAvg = 1500, TxBpsMax = 2000, RxBytes = 250, TxBytes = 150,
            Load1Avg = 150, Load1Max = 200,
        });
        await flush.FlushAsync(DateTime.UtcNow, includeOpenBuckets: false, default);

        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.Equal(60, await db.Metrics1m.CountAsync(m => m.NodeId == rt.Id));
        var merged = await db.Metrics1m.SingleAsync(m => m.NodeId == rt.Id && m.Ts == baseTs);
        Assert.Equal(4, merged.Samples);
        Assert.Equal(200, merged.CpuAvg);
        Assert.Equal(400, merged.CpuMax);
        Assert.Equal(350, merged.RxBytes);
        Assert.Equal(200, merged.TxBytes);
    }

    [Fact]
    public async Task AlertsEndpoint_ClampsPageSizeZeroTo200()
    {
        using var client = await factory.LoginAsync();
        var resp = await client.GetAsync("/api/alerts?pageNo=1&pageSize=0");
        resp.EnsureSuccessStatusCode();
        var data = await MasterFactory.DataAsync(resp);
        Assert.Equal(200, data.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task DatabaseBackups_HasExtendedTimeout_AndRespectsCancellation()
    {
        Assert.True(DatabaseBackups.VacuumTimeoutSeconds >= 300);
        var backups = factory.Services.GetRequiredService<DatabaseBackups>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backups.CreateAsync(cts.Token));
    }

    // ------------------------------------------------------------------ P1-10: PublicMetadata Slimming & NotificationDispatcher

    [Fact]
    public async Task PublicMetadata_AttachesProbesOnlyForChangedNodes_WhenSpecificIdsProvided()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var nodes = app.Services.GetRequiredService<NodeService>();
        var builder = app.Services.GetRequiredService<LiveSnapshotBuilder>();

        var n1 = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"meta-n1","publicVisible":true}""").RootElement, default);
        var n2 = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"meta-n2","publicVisible":true}""").RootElement, default);

        var partial = builder.PublicMetadata(new HashSet<int> { n1.Id }, includeAllProbes: false);
        Assert.NotNull(partial.Single(x => x.Id == n1.Id).Probes);
        Assert.Null(partial.Single(x => x.Id == n2.Id).Probes);

        var full = builder.PublicMetadata(null, includeAllProbes: true);
        Assert.NotNull(full.Single(x => x.Id == n1.Id).Probes);
        Assert.NotNull(full.Single(x => x.Id == n2.Id).Probes);
    }

    [Fact]
    public void NotificationDispatcher_ParseRetryAfter_Honors429DeltaAndBounds()
    {
        using var resp429 = new HttpResponseMessage((HttpStatusCode)429);
        resp429.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
        Assert.Equal(TimeSpan.FromSeconds(45), NotificationDispatcher.ParseRetryAfter(resp429));

        using var respHuge = new HttpResponseMessage((HttpStatusCode)429);
        respHuge.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5000));
        Assert.Equal(TimeSpan.FromSeconds(600), NotificationDispatcher.ParseRetryAfter(respHuge));

        using var resp500 = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        resp500.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        Assert.Null(NotificationDispatcher.ParseRetryAfter(resp500));
    }

    [Fact]
    public async Task DisablingChannel_CancelsPendingOutboxRowsImmediately()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        using var client = await LoginIsolatedAsync(app);
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();

        var created = await client.PostAsJsonAsync("/api/settings/channels", new
        {
            name = "disable-cancel-hook",
            type = "webhook",
            enabled = true,
            config = new { url = "https://hooks.example.com/disable-test" },
        });
        created.EnsureSuccessStatusCode();
        var chId = (await MasterFactory.DataAsync(created)).GetProperty("id").GetInt32();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.NotificationOutbox.Add(new NotificationOutbox
            {
                ChannelId = chId,
                Kind = DeliveryKind.Firing,
                Payload = "{}",
                CreatedAt = DateTime.UtcNow,
                NextAttemptAt = DateTime.UtcNow.AddHours(1),
                Status = 0,
            });
            await db.SaveChangesAsync();
        }

        var patch = await client.PatchAsJsonAsync($"/api/settings/channels/{chId}", new { enabled = false });
        patch.EnsureSuccessStatusCode();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = await db.NotificationOutbox.AsNoTracking().SingleAsync(x => x.ChannelId == chId);
            Assert.Equal(3, row.Status);
        }
    }
}
