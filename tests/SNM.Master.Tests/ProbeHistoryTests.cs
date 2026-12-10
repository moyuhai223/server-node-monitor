using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SNM.Contracts.Dtos;
using SNM.Master.Background;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public class ProbeHistoryTests(MasterFactory app) : IClassFixture<MasterFactory>
{
    [Fact]
    public async Task Pages_history_and_prunes_only_expired_hours()
    {
        using var admin = await app.LoginAsync();
        var result = await MasterFactory.DataAsync(await admin.PostAsJsonAsync("/api/nodes", new { publicName = "retention" }));
        var id = result.GetProperty("id").GetInt32();
        var unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var first = ProbeHour.FirstHour(unix, 30);
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>().CreateDbContextAsync();
        // Hour immediately before the retention boundary, the boundary, plus 51 recent hours.
        foreach (var hour in new[] { first - 3600, first }.Concat(Enumerable.Range(0, 51).Select(i => first + (600 + i) * 3600)))
            db.ProbeHours.Add(new() { NodeId = id, Hour = hour, TargetId = 1, Revision = "r", Success = 1 });
        await db.SaveChangesAsync();
        var path = $"/api/settings/probes/history/{id}?days=30&page=";
        var p1 = await MasterFactory.DataAsync(await admin.GetAsync(path + "1"));
        var p2 = await MasterFactory.DataAsync(await admin.GetAsync(path + "2"));
        Assert.True(p1.GetProperty("hasMore").GetBoolean()); Assert.False(p2.GetProperty("hasMore").GetBoolean());
        Assert.Equal(50, p1.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain(p2.GetProperty("items").EnumerateArray(), i => i.GetProperty("hour").GetInt64() < first);
        await RetentionService.PruneProbeHoursAsync(db, unix, default);
        Assert.Equal(52, await db.ProbeHours.CountAsync(x => x.NodeId == id));
        Assert.True(await db.ProbeHours.AnyAsync(x => x.NodeId == id && x.Hour == first));
    }

    [Fact]
    public async Task New_samples_only_retry_hour_boundary_revisions_and_admin_visibility()
    {
        using var admin = await app.LoginAsync();
        var created = await MasterFactory.DataAsync(await admin.PostAsJsonAsync("/api/nodes", new { publicName = "history" }));
        var id = created.GetProperty("id").GetInt32();
        var path = $"/api/settings/probes/history/{id}";
        using var anon = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path + "?days=31")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path + "?page=0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(path + "9999")).StatusCode);
        var svc = app.Services.GetRequiredService<ProbeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var node = registry.Get(id)!; node.Registered = node.Connected = true; node.ConnectionId = "history-c";
        var target = new ProbeTarget { Id = 42, Name = "线路 ' A", Address = "first.invalid", NodeIds = [id], IntervalSec = 10 };
        await svc.SaveAsync([target], default);
        var start = DateTimeOffset.FromUnixTimeSeconds(ProbeHour.FirstHour(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1) + 3600).UtcDateTime;
        var rev = svc.Targets.Single().Revision;
        bool Record(byte status, int sec, int us = -1) => svc.Accept(node, "history-c", new ProbeResultDto {
            Id = 42, Revision = rev, Status = status, Microseconds = us }, start.AddSeconds(sec));
        Assert.True(Record(0, 0, 0)); Assert.False(Record(0, 1, 123));
        Assert.True(Record(1, 10)); Assert.True(Record(2, 20)); Assert.True(Record(3, 30));
        var flush = ActivatorUtilities.CreateInstance<MinuteFlushService>(app.Services);
        var factory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        // Reject the SQL write once, then add another point before retrying.
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_probe BEFORE INSERT ON ProbeHours BEGIN SELECT RAISE(ABORT,'test'); END");
        await flush.FlushAsync(DateTime.UtcNow, false, default);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_probe");
        Assert.True(Record(0, 40, 2000));
        await flush.FlushAsync(DateTime.UtcNow, false, default);
        Assert.True(Record(0, 50, 1000)); Assert.True(Record(3, 3600));
        await svc.SaveAsync([target with { Address = "second.invalid" }], default);
        Assert.False(Record(0, 70, 1)); rev = svc.Targets.Single().Revision;
        Assert.True(Record(1, 70));
        await flush.FlushAsync(DateTime.UtcNow, false, default);
        await flush.FlushAsync(DateTime.UtcNow, false, default);
        await svc.SaveAsync([], default);
        var data = await MasterFactory.DataAsync(await admin.GetAsync(path));
        var items = data.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(3, items.Length);
        Assert.Equal(1, items[0].GetProperty("unsupported").GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, items[0].GetProperty("failurePct").ValueKind);
        var original = items.Single(p => p.GetProperty("success").GetInt32() == 3);
        Assert.Equal(1, original.GetProperty("avgMs").GetDouble());
        Assert.Equal(40, original.GetProperty("failurePct").GetDouble());
        Assert.Equal(1, original.GetProperty("error").GetInt32());
        Assert.Equal(1, original.GetProperty("timeout").GetInt32());
        Assert.Equal(1, original.GetProperty("unsupported").GetInt32());
        var changed = items.Single(p => p.GetProperty("revision").GetString() == rev);
        Assert.Equal(100, changed.GetProperty("failurePct").GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, changed.GetProperty("avgMs").ValueKind);
        Assert.False(data.GetProperty("hasMore").GetBoolean());
        Assert.Empty((await MasterFactory.DataAsync(await admin.GetAsync(path + "?page=2"))).GetProperty("items").EnumerateArray());
        // Persisted rows (new context), no retained history when the node is deleted.
        await using var fresh = await factory.CreateDbContextAsync();
        Assert.Equal(3, await fresh.ProbeHours.CountAsync(h => h.NodeId == id));
        await fresh.Nodes.Where(n => n.Id == id).ExecuteDeleteAsync();
        Assert.False(await fresh.ProbeHours.AnyAsync(h => h.NodeId == id));
    }
}
