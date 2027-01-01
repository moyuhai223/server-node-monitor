using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SNM.Master.Data;
using SNM.Master.Options;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public class BrandingTests(MasterFactory app) : IClassFixture<MasterFactory>
{
    [Fact]
    public async Task LoginAndPublicDashboardExposeOnlyTheShortMasterVersion()
    {
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/api/version");
        var data = await MasterFactory.DataAsync(response);
        var version = Assert.Single(data.EnumerateObject());
        Assert.Equal("version", version.Name);
        Assert.Equal(AppInfo.ShortVersion, version.Value.GetString());
        Assert.DoesNotContain("+", AppInfo.ShortVersion);
        var builder = app.Services.GetRequiredService<SNM.Master.Runtime.LiveSnapshotBuilder>();
        Assert.Equal(AppInfo.ShortVersion, builder.PublicSnapshot(DateTime.UtcNow).Site.Version);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/system/info")).StatusCode);
    }

    [Theory]
    [InlineData("Server Node Monitor", "节点状态", "闪电监控", "闪电监控")]
    [InlineData("Server Node Monitor", "North / 华北", "闪电监控", "North / 华北")]
    [InlineData("Ops", "节点状态", "Ops", "节点状态")]
    [InlineData("Ops", "Server Node Monitor Labs", "Ops", "Server Node Monitor Labs")]
    public async Task OnlyStockTitlesAreAliasedOnLoad(string site, string dashboard, string expectedSite, string expectedDashboard)
    {
        var factory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
        var settings = new SettingsService(factory, NullLogger<SettingsService>.Instance);
        await settings.SetInternalAsync("site.title", SettingsService.J(site));
        await settings.SetInternalAsync("site.publicTitle", SettingsService.J(dashboard));
        await settings.InitializeAsync(new SnmOptions(), default);
        Assert.Equal(expectedSite, settings.Snapshot.SiteTitle);
        Assert.Equal(expectedDashboard, settings.Snapshot.PublicTitle);
        Assert.Equal(expectedSite, settings.Export()["site"]!["title"]!.GetValue<string>());
        Assert.Equal(expectedDashboard, settings.Export()["site"]!["publicTitle"]!.GetValue<string>());
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Settings.Where(x => x.Key == "site.title" || x.Key == "site.publicTitle")
            .ToDictionaryAsync(x => x.Key, x => x.Value);
        Assert.Equal(SettingsService.J(site).GetRawText(), rows["site.title"]);
        Assert.Equal(SettingsService.J(dashboard).GetRawText(), rows["site.publicTitle"]);
    }
}
