using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SNM.Master.Data;
using SNM.Master.Options;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class PublicPolicyUpgradeTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyHardwareSettingSeedsOsOnce(bool legacy)
    {
        using var admin = await factory.LoginAsync();
        var dbs = factory.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
        await using (var db = await dbs.CreateDbContextAsync())
        {
            await db.Settings.Where(x => x.Key == "public.showOs" || x.Key == "public.showCountry" || x.Key == "public.showProbes").ExecuteDeleteAsync();
            var raw = legacy ? "true" : "false";
            await db.Settings.Where(x => x.Key == "public.showSpecs").ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, raw));
        }
        var cfg = new SettingsService(dbs, NullLogger<SettingsService>.Instance);
        await cfg.InitializeAsync(new SnmOptions(), default);
        Assert.Equal(legacy, cfg.Snapshot.ShowOs);
        Assert.True(cfg.Snapshot.ShowCountry);
        Assert.True(cfg.Snapshot.ShowProbes);
        await cfg.SetInternalAsync("public.showOs", SettingsService.J(!legacy), default);
        var restarted = new SettingsService(dbs, NullLogger<SettingsService>.Instance);
        await restarted.InitializeAsync(new SnmOptions(), default);
        Assert.Equal(legacy, restarted.Snapshot.ShowSpecs);
        Assert.Equal(!legacy, restarted.Snapshot.ShowOs);
    }
}
