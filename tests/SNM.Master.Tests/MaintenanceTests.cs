using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Alerting;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class MaintenanceApiTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    private async Task<(HttpClient Client, int Id, string Key)> NewNode()
    {
        var client = await factory.LoginAsync();
        var data = await MasterFactory.DataAsync(await client.PostAsJsonAsync("/api/nodes", new { publicName = "maintenance-" + Guid.NewGuid().ToString("N")[..8] }));
        return (client, data.GetProperty("id").GetInt32(), data.GetProperty("agentKey").GetString()!);
    }
    private IDbContextFactory<SnmDbContext> Db => factory.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
    private NodeRegistry Registry => factory.Services.GetRequiredService<NodeRegistry>();
    private Task<HttpResponseMessage> Set(HttpClient c, int id, object body) => c.PostAsJsonAsync($"/api/nodes/{id}/maintenance", body);

    [Fact]
    public async Task AuthenticatedStartEndPreservesNodeFlagsAndPersistsDeadline()
    {
        var (c,id,_) = await NewNode(); var until = DateTimeOffset.UtcNow.AddHours(1).ToOffset(TimeSpan.FromHours(8));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Set(factory.CreateClient(), id, new { until })).StatusCode);
        var data = await MasterFactory.DataAsync(await Set(c,id,new { until, reason="private-maintenance-reason" }));
        Assert.True(data.GetProperty("maintenance").GetProperty("active").GetBoolean()); Assert.True(data.GetProperty("enabled").GetBoolean()); Assert.True(data.GetProperty("publicVisible").GetBoolean());
        await using (var db = await Db.CreateDbContextAsync())
        {
            var row = await db.Nodes.FindAsync(id); Assert.Equal(until.UtcDateTime, row!.MaintenanceUntilUtc);
            Registry.Upsert(row); // SQLite materializes an unspecified DateTime kind.
        }
        var reloadedJson = await MasterFactory.DataAsync(await c.GetAsync($"/api/nodes/{id}"));
        Assert.EndsWith("Z",reloadedJson.GetProperty("maintenance").GetProperty("until").GetString());
        Assert.Equal(until.UtcDateTime,reloadedJson.GetProperty("maintenance").GetProperty("until").GetDateTime());
        var publicJson = JsonSerializer.Serialize(factory.Services.GetRequiredService<LiveSnapshotBuilder>().PublicSnapshot(DateTime.UtcNow));
        Assert.DoesNotContain("private-maintenance-reason",publicJson); Assert.DoesNotContain("Maintenance",publicJson);
        var ended = await MasterFactory.DataAsync(await Set(c,id,new { until=(DateTime?)null }));
        Assert.False(ended.GetProperty("maintenance").GetProperty("active").GetBoolean()); Assert.Equal(JsonValueKind.Null, ended.GetProperty("maintenance").GetProperty("reason").ValueKind);
        Assert.NotNull(Registry.Get(id)!.Meta.MaintenanceStartedAtUtc);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"until\":42}")]
    [InlineData("{\"until\":\"not-a-date\"}")]
    [InlineData("{\"until\":\"2026-12-09T12:00:00\"}")]
    [InlineData("{\"until\":\"2000-01-01T00:00:00Z\"}")]
    [InlineData("{\"until\":\"9999-12-31T23:59:59Z\"}")]
    [InlineData("{\"until\":null,\"reason\":42}")]
    public async Task InvalidInputIsRejectedWithoutChangingNode(string raw)
    {
        var (c,id,_) = await NewNode(); using var json = JsonDocument.Parse(raw);
        Assert.Equal(HttpStatusCode.BadRequest,(await Set(c,id,json.RootElement)).StatusCode); Assert.Null(Registry.Get(id)!.Meta.MaintenanceUntilUtc);
    }
    [Fact]
    public async Task UnknownNodeAndExcessReasonAreRejected()
    {
        var (c,id,_) = await NewNode(); Assert.Equal(HttpStatusCode.NotFound,(await Set(c,int.MaxValue,new { until=DateTime.UtcNow.AddHours(1) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await Set(c,id,new { until=DateTime.UtcNow.AddHours(1),reason=new string('x',201) })).StatusCode);
    }
    [Fact]
    public async Task ExpiryIsComputedWithoutTimerAndReloadKeepsMaintenance()
    {
        var (c,id,_) = await NewNode(); var until=DateTime.UtcNow.AddHours(1); (await Set(c,id,new { until })).EnsureSuccessStatusCode();
        var settings=factory.Services.GetRequiredService<SettingsService>();
        var reloaded=new NodeRegistry(Db,settings,Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeRegistry>.Instance);
        await reloaded.LoadAsync(default); Assert.True(reloaded.Get(id)!.Meta.IsInMaintenance(until.AddTicks(-1))); Assert.False(reloaded.Get(id)!.Meta.IsInMaintenance(until));
        await using (var db=await Db.CreateDbContextAsync()) { var row=(await db.Nodes.FindAsync(id))!;row.MaintenanceUntilUtc=DateTime.UtcNow.AddSeconds(-1);await db.SaveChangesAsync(); Registry.Upsert(row); }
        var dto=await MasterFactory.DataAsync(await c.GetAsync($"/api/nodes/{id}")); Assert.False(dto.GetProperty("maintenance").GetProperty("active").GetBoolean());
    }
    [Fact]
    public async Task EnteringMaintenanceSuppressesExistingPendingDeliveries()
    {
        var (c,id,_) = await NewNode();
        await using (var db=await Db.CreateDbContextAsync())
        {
            var channel=new NotificationChannel { Name="disabled-fixture",Type="webhook",Enabled=false }; var ev=new AlertEvent { NodeId=id,StartedAt=DateTime.UtcNow };
            db.AddRange(channel,ev);await db.SaveChangesAsync();db.NotificationOutbox.Add(new() { ChannelId=channel.Id,EventId=ev.Id,CreatedAt=DateTime.UtcNow,NextAttemptAt=DateTime.UtcNow,Payload="{}" }); await db.SaveChangesAsync();
        }
        (await Set(c,id,new { until=DateTime.UtcNow.AddHours(1) })).EnsureSuccessStatusCode();
        await using var check=await Db.CreateDbContextAsync();
        Assert.Equal(3,await check.NotificationOutbox.Where(x=>check.AlertEvents.Any(e=>e.Id==x.EventId&&e.NodeId==id)).Select(x=>x.Status).SingleAsync());
        (await Set(c,id,new { until=(DateTime?)null })).EnsureSuccessStatusCode();
        Assert.Equal(3,await check.NotificationOutbox.Where(x=>check.AlertEvents.Any(e=>e.Id==x.EventId&&e.NodeId==id)).Select(x=>x.Status).SingleAsync());
    }
    [Fact]
    public async Task MaintenanceSkipsExpiryAndEndsWithoutFakingRecovery()
    {
        var (c,id,_) = await NewNode();var node=Registry.Get(id)!;var engine=factory.Services.GetRequiredService<AlertEngine>();var now=DateTime.UtcNow;
        (await Set(c,id,new { until=now.AddHours(1) })).EnsureSuccessStatusCode();
        (await c.PatchJsonAsync($"/api/nodes/{id}",new { finance=new { expiresAt=DateOnly.FromDateTime(now.AddDays(5)) } })).EnsureSuccessStatusCode();
        await using (var db=await Db.CreateDbContextAsync()) Assert.False(await db.AlertEvents.AnyAsync(e=>e.NodeId==id));
        (await Set(c,id,new { until=(DateTime?)null })).EnsureSuccessStatusCode();await engine.EvaluateExpiryAsync(node,now.AddSeconds(1),default);
        await using (var db=await Db.CreateDbContextAsync()) Assert.Equal(1,await db.AlertEvents.CountAsync(e=>e.NodeId==id && e.Status==1));
        (await Set(c,id,new { until=now.AddHours(1) })).EnsureSuccessStatusCode();
        (await c.PatchJsonAsync($"/api/nodes/{id}",new { finance=new { expiresAt=DateOnly.FromDateTime(now.AddDays(60)) } })).EnsureSuccessStatusCode();
        await using (var db=await Db.CreateDbContextAsync()) Assert.Equal(1,await db.AlertEvents.CountAsync(e=>e.NodeId==id && e.Status==1));
        (await Set(c,id,new { until=(DateTime?)null })).EnsureSuccessStatusCode(); await engine.EvaluateExpiryAsync(node,now.AddSeconds(2),default);
        await using (var db=await Db.CreateDbContextAsync()) Assert.Equal(1,await db.AlertEvents.CountAsync(e=>e.NodeId==id && e.Status==2));
    }
    [Fact]
    public async Task PendingThresholdDoesNotCountMaintenanceTime()
    {
        var (c,id,_) = await NewNode(); var node=Registry.Get(id)!;var engine=factory.Services.GetRequiredService<AlertEngine>();
        await engine.StopAsync(default);
        var settings=factory.Services.GetRequiredService<SettingsService>().Snapshot;
        var method=typeof(AlertEngine).GetMethod("EvaluateNodeAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var now=DateTime.UtcNow;node.Meta.FirstSeenAt=now.AddHours(-1);node.LastSeenAt=now.AddMinutes(-5);
        Task Evaluate() => (Task)method.Invoke(engine,[node,settings,DateTime.UtcNow,CancellationToken.None])!;
        await Evaluate();
        (await Set(c,id,new {until=now.AddHours(1)})).EnsureSuccessStatusCode();
        node.Meta.FirstSeenAt=now.AddHours(-1);await Evaluate();
        (await Set(c,id,new {until=(DateTime?)null})).EnsureSuccessStatusCode();
        node.Meta.FirstSeenAt=now.AddHours(-1);await Evaluate();
        await using (var db=await Db.CreateDbContextAsync()) Assert.False(await db.AlertEvents.AnyAsync(e=>e.NodeId==id));
        await Evaluate();
        await using (var db=await Db.CreateDbContextAsync()) Assert.Single(await db.AlertEvents.Where(e=>e.NodeId==id).ToListAsync());
    }
    [Fact]
    public async Task MaintenanceDoesNotStopAgentHeartbeatOrTrafficAccounting()
    {
        var (c,id,key)=await NewNode();(await Set(c,id,new {until=DateTime.UtcNow.AddHours(1)})).EnsureSuccessStatusCode();
        await using var hub=new HubConnectionBuilder().WithUrl(factory.Server.BaseAddress+HubRoutes.Agent.TrimStart('/'),HttpTransportType.LongPolling,o=>
        {o.Headers[ProtocolConstants.AgentKeyHeader]=key;o.HttpMessageHandlerFactory=_=>factory.Server.CreateHandler();}).AddMessagePackProtocol().Build();
        await hub.StartAsync();await hub.InvokeAsync<AgentConfigDto>(AgentHubMethods.Register,new RegisterDto { AgentVersion="test",Hostname="fixture",Os="Debian 12",Arch="x64",CpuCores=2,MemTotalMb=2048,IntervalMs=2000,Disks=[],Ips=[] });
        for(uint seq=1;seq<=2;seq++) await hub.SendAsync(AgentHubMethods.Heartbeat,new HeartbeatDto {Seq=seq,ElapsedMs=seq==1?0u:2000u,Cpu=500,MemUsedMb=512,DiskUsedMb=[],NetRxBytes=seq*1000,NetTxBytes=seq*2000});
        var node=Registry.Get(id)!;for(var i=0;i<100&&node.LastSeq<2;i++) await Task.Delay(20);
        Assert.Equal(2u,node.LastSeq);Assert.Equal(500,node.Live!.Cpu);Assert.Equal(1000,node.Traffic.PerRx);Assert.True(node.Meta.IsInMaintenance(DateTime.UtcNow));
    }
}

public sealed class MaintenanceMigrationTests
{
    [Fact]
    public async Task PhaseOneDatabaseUpgradePreservesNodesAndPendingOutbox()
    {
        var path = Path.Combine(Path.GetTempPath(), $"snm-maintenance-migration-{Guid.NewGuid():N}.db");
        try
        {
            await using var db = new SnmDbContext(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
            await db.Database.MigrateAsync();
            var node = new Node { PublicName="existing-node", AgentKey="existing-key", TrafficLimitBytes=12345, AdminRemark="existing-note" };
            var channel = new NotificationChannel { Name="existing-channel", Type="webhook", Enabled=false };
            db.AddRange(node,channel); await db.SaveChangesAsync();
            var ev = new AlertEvent { NodeId=node.Id, StartedAt=DateTime.UtcNow };db.Add(ev);await db.SaveChangesAsync();
            db.NotificationOutbox.Add(new() { EventId=ev.Id,ChannelId=channel.Id,Payload="fixture",CreatedAt=DateTime.UtcNow,NextAttemptAt=DateTime.UtcNow });await db.SaveChangesAsync();
            await db.GetService<IMigrator>().MigrateAsync("20261208140055_DurableNotificationOutbox");
            db.ChangeTracker.Clear(); await db.Database.MigrateAsync();
            var restored = await db.Nodes.SingleAsync(); Assert.Equal("existing-key",restored.AgentKey);Assert.Equal(12345,restored.TrafficLimitBytes);Assert.Equal("existing-note",restored.AdminRemark);Assert.Null(restored.MaintenanceUntilUtc);
            Assert.Equal(0,(await db.NotificationOutbox.SingleAsync()).Status);Assert.False(db.Database.HasPendingModelChanges());
        }
        finally { File.Delete(path); }
    }
}
