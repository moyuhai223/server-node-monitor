using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using SNM.Master.Api;
using SNM.Master.Config;
using SNM.Master.Options;

namespace SNM.Master.Tests;

public sealed class DeploymentSecurityTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    private const string Admin = "https://admin.example.test";
    private const string Public = "https://status.example.test";

    [Theory]
    [InlineData("")]
    [InlineData("  fixture-value  ")]
    public void BootstrapPasswordIsNotSilentlyChangedOrInherited(string value)
    {
        var config = EnvAlias.Read(k => k == "SNM_ADMIN_PASSWORD" ? value : null).ToDictionary();
        Assert.Equal(value, config["Snm:Admin:Password"]);
    }

    [Theory]
    [InlineData("http://admin.example.test", Public)]
    [InlineData(Admin, "")]
    [InlineData(Admin, "https://admin.example.test:9443")]
    [InlineData(Admin, Public + "/path")]
    [InlineData(Admin + "?a=1", Public)]
    public void InvalidOriginPairsFailClosed(string admin, string dashboard) =>
        Assert.Throws<InvalidOperationException>(() => new OriginBoundary(new SnmOptions { AdminOrigin = admin, PublicBaseUrl = dashboard }));

    [Fact]
    public async Task IsolatedOriginsSeparateManagementAndThemeFiles()
    {
        using var app = factory.WithIsolatedWebHostBuilder(b =>
        {
            b.UseSetting("Snm:AdminOrigin", Admin);
            b.UseSetting("Snm:PublicBaseUrl", Public);
            b.UseSetting("Snm:TrustSameOriginThemes", "false");
        });
        using var admin = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Admin) });
        using var dash = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Public) });
        Assert.Equal(HttpStatusCode.OK, (await dash.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await dash.GetAsync("/admin/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await dash.GetAsync("/api/user/detail")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await dash.PostAsync("/hubs/admin/negotiate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/themes/default/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await dash.GetAsync("https://unknown.example.test/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("http://admin.example.test/api/user/detail")).StatusCode);
        admin.DefaultRequestHeaders.Add("Origin", Public);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/auth/refresh", new { })).StatusCode);
        admin.DefaultRequestHeaders.Remove("Origin");
        admin.DefaultRequestHeaders.Add("Origin", Admin);
        var login = await admin.PostAsJsonAsync("/api/auth/login", new { username = MasterFactory.AdminUser, password = MasterFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        Assert.True(login.Headers.CacheControl!.NoStore);
        Assert.Contains("; secure", login.Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
        var data = await MasterFactory.DataAsync(login);
        Assert.False(data.TryGetProperty("refreshToken", out _));
        admin.DefaultRequestHeaders.Authorization = new("Bearer", data.GetProperty("accessToken").GetString());
        var result = await MasterFactory.DataAsync(await admin.GetAsync("/api/settings/themes"));
        Assert.True(result.GetProperty("isolated").GetBoolean());
        Assert.True(result.GetProperty("allowUploads").GetBoolean());
        Assert.All(result.GetProperty("items").EnumerateArray(), item =>
            Assert.StartsWith(Public + "/themes/", item.GetProperty("url").GetString()));
    }

    [Fact]
    public async Task DefaultSingleOriginKeepsBuiltInsAndRejectsUploads()
    {
        Assert.False(new OriginBoundary(new SnmOptions()).AllowUploads);
        using var app = factory.WithIsolatedWebHostBuilder(b => b.UseSetting("Snm:TrustSameOriginThemes", "false"));
        using var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = MasterFactory.AdminUser, password = MasterFactory.AdminPassword });
        var data = await MasterFactory.DataAsync(login);
        client.DefaultRequestHeaders.Authorization = new("Bearer", data.GetProperty("accessToken").GetString());
        var result = await MasterFactory.DataAsync(await client.GetAsync("/api/settings/themes"));
        Assert.False(result.GetProperty("allowUploads").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/settings/themes", new ByteArrayContent([]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/themes/default/")).StatusCode);
    }

    [Fact]
    public async Task SingleOriginRejectsCrossSiteBrowserRefresh()
    {
        using var browser = factory.CreateClient();
        browser.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync("/api/auth/refresh", new { })).StatusCode);
    }

    [Fact]
    public async Task AdminHubRequiresTicketForQueryButAcceptsAuthenticatedHeader()
    {
        using var admin = await factory.LoginAsync();
        using var guest = factory.CreateClient();
        const string path = "/hubs/admin/negotiate?negotiateVersion=1";
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync(path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync(path + "&access_token=not-a-ticket", null)).StatusCode);
        // Even with a valid Authorization header the URL must not silently accept a non-ticket value.
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsync(path + "&access_token=not-a-ticket", null)).StatusCode);
    }
}
