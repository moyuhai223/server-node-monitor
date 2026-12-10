using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Alerting;
using SNM.Master.Data;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public class ProbeAlarmTests(MasterFactory app) : IClassFixture<MasterFactory>
{
    [Fact]
    public async Task Only_distinct_new_samples_fire_and_recover()
    {
        using var admin = await app.LoginAsync();
        var info = await MasterFactory.DataAsync(await admin.PostAsJsonAsync("/api/nodes",new {publicName="alarm-fixture"}));
        var node = app.Services.GetRequiredService<NodeRegistry>().Get(info.GetProperty("id").GetInt32())!;
        var engine = app.Services.GetRequiredService<AlertEngine>();
        await engine.StopAsync(default);
        var cfg = app.Services.GetRequiredService<SettingsService>();
        var probes = app.Services.GetRequiredService<ProbeService>();
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>().CreateDbContextAsync();
        var target = new ProbeTarget { Id=1, Name="route A", Address="fixture.invalid", IntervalSec=10, AllNodes=true };
        await probes.SaveAsync([target],default);
        var rev = probes.Targets.Single().Revision;
        node.Registered=node.Connected=true;node.ConnectionId="fixture";
        var now=DateTime.UtcNow;
        Task Tick()=>engine.EvaluateProbeAlarmsAsync(node,now,default);
        async Task Sample(byte status)
        {
            now=now.AddSeconds(10);
            Assert.True(probes.Accept(node,"fixture",new ProbeResultDto {Id=1, Revision=rev, Status=status, Microseconds=0},now));
            await Tick();
        }
        var events=db.AlertEvents.AsNoTracking().Where(e=>e.NodeId==node.Id && e.Rule==7);
        Assert.False(cfg.Snapshot.ProbeEnabled);
        await Sample(1); await Sample(1); await Sample(1);
        Assert.False(await events.AnyAsync());
        (await admin.PatchJsonAsync("/api/settings",new {alert=new {probeEnabled=true}})).EnsureSuccessStatusCode();
        await Tick(); await Sample(1); await Tick(); await Tick();
        await Sample(2); Assert.False(await events.AnyAsync());
        await Sample(3); await Sample(1); await Sample(2);
        now=now.AddMinutes(5);await Sample(1);await Sample(1);
        Assert.False(await events.AnyAsync());
        await Sample(2); Assert.Equal(1,(await events.SingleAsync()).Status);
        await Sample(0);await Tick(); Assert.Equal(1,(await events.SingleAsync()).Status);
        node.Meta.MaintenanceStartedAtUtc=now;node.Meta.MaintenanceUntilUtc=now.AddMinutes(1);
        await Sample(0);await Sample(0); Assert.Equal(1,(await events.SingleAsync()).Status);
        node.Meta.MaintenanceUntilUtc=null;
        await Sample(0);Assert.Equal(1,(await events.SingleAsync()).Status);
        await Sample(0); Assert.Equal(2,(await events.SingleAsync()).Status);
        Assert.Contains("route A",(await events.SingleAsync()).Message);
        await Sample(1);await Sample(1);
        await probes.SaveAsync([target with {Address="changed.invalid"}],default);
        rev=probes.Targets.Single().Revision;await Sample(1);
        Assert.Equal(1,await events.CountAsync());
    }
}
