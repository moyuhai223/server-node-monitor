using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using SNM.Contracts;
using SNM.Master.Alerting;
using SNM.Master.Api;
using SNM.Master.Auth;
using SNM.Master.Background;
using SNM.Master.Config;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Options;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class P3GovernancePolishTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    [Fact]
    public async Task Scheduled_backups_support_compatibility_restore_script_and_delete()
    {
        using var admin = await factory.LoginAsync();
        using var guest = factory.CreateClient();
        var backups = factory.Services.GetRequiredService<DatabaseBackups>();
        var day = new DateOnly(2026, 12, 12);
        var created = await backups.CreateScheduledAsync(day, 5, default);
        var basePath = $"/api/system/backups/scheduled/{created.Id}";

        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(basePath + "/compatibility")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(basePath + "/restore-script")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.DeleteAsync(basePath)).StatusCode);

        var compat = await MasterFactory.DataAsync(await admin.GetAsync(basePath + "/compatibility"));
        Assert.False(compat.GetProperty("needsMigration").GetBoolean());

        using var scriptResp = await admin.GetAsync(basePath + "/restore-script");
        scriptResp.EnsureSuccessStatusCode();
        Assert.True(scriptResp.Headers.CacheControl!.NoStore);
        var script = await scriptResp.Content.ReadAsStringAsync();
        Assert.Contains($"backups/scheduled/{created.Id}.db", script);
        Assert.Contains("HOME=\"$DATA\"", script);
        Assert.Contains("DOTNET_BUNDLE_EXTRACT_BASE_DIR=\"$DATA/.net\"", script);
        Assert.Contains("--dry-run", script);
        Assert.DoesNotContain("@@", script);
        Assert.DoesNotContain("sudo", script);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(basePath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(basePath)).StatusCode);
    }

    [Fact]
    public async Task Disabling_auto_backup_silently_closes_open_backup_failure_incident()
    {
        var dir = Path.Combine(Path.GetTempPath(), "snm-p3-bks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new DataPaths(dir);
            Directory.CreateDirectory(paths.BackupsDir);
            var dbOpts = new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={paths.DbPath};Pooling=False").Options;
            var dbFactory = new SimpleFactory(dbOpts);
            await using (var db = dbFactory.CreateDbContext()) await db.Database.MigrateAsync();

            var settings = new SettingsService(dbFactory, NullLogger<SettingsService>.Instance);
            await settings.InitializeAsync(new SnmOptions { TimeZone = "UTC" }, default);
            await settings.UpdateAsync(new Dictionary<string, System.Text.Json.JsonElement> { ["backup.autoEnabled"] = SettingsService.J(true) });

            var backups = new DatabaseBackups(paths);
            var dispatcher = new NotificationDispatcher(dbFactory, new DummyHttpFactory(), settings, NullLogger<NotificationDispatcher>.Instance);
            var registry = new NodeRegistry(dbFactory, settings, NullLogger<NodeRegistry>.Instance);
            using var worker = new BackupSchedulerService(backups, settings, dbFactory, dispatcher, registry, NullLogger<BackupSchedulerService>.Instance);

            // Force a backup failure by placing a file where the scheduled directory belongs.
            var blocker = Path.Combine(paths.BackupsDir, "scheduled");
            await File.WriteAllTextAsync(blocker, "blocker");
            var due = new DateTime(2026, 12, 15, 4, 0, 0, DateTimeKind.Utc);
            await worker.RunDueAsync(due, default);

            await using (var db = dbFactory.CreateDbContext())
            {
                var firing = await db.AlertEvents.SingleAsync();
                Assert.Equal(AlertEventStatus.Firing, firing.Status);
            }
            Assert.NotNull((await worker.StatusAsync(default)).OpenEventId);

            // Disable auto backup -> next tick resolves the firing incident silently without recovery notification.
            await settings.UpdateAsync(new Dictionary<string, System.Text.Json.JsonElement> { ["backup.autoEnabled"] = SettingsService.J(false) });
            await worker.RunDueAsync(due.AddMinutes(5), default);

            var status = await worker.StatusAsync(default);
            Assert.Null(status.OpenEventId);
            Assert.Null(status.LastError);
            await using (var db = dbFactory.CreateDbContext())
            {
                var ev = await db.AlertEvents.SingleAsync();
                Assert.Equal(AlertEventStatus.Resolved, ev.Status);
                Assert.NotNull(ev.ResolvedAt);
                Assert.Equal(0, await db.NotificationOutbox.CountAsync(x => x.Kind == DeliveryKind.Recovery));
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void EnvAlias_clears_inherited_list_items_beyond_new_length()
    {
        var baseConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Snm:KnownProxies:0"] = "127.0.0.1",
                ["Snm:KnownProxies:1"] = "::1",
                ["Snm:KnownNetworks:0"] = "172.16.0.0/12",
                ["Snm:KnownNetworks:1"] = "10.0.0.0/8",
            })
            .Build();

        var env = new Dictionary<string, string>
        {
            ["SNM_KNOWN_PROXIES"] = "10.0.0.5",
            ["SNM_KNOWN_NETWORKS"] = "",
        };

        var merged = new ConfigurationBuilder()
            .AddConfiguration(baseConfig)
            .AddInMemoryCollection(EnvAlias.Read(k => env.GetValueOrDefault(k), baseConfig))
            .Build();

        var snm = merged.GetSection(SnmOptions.Section).Get<SnmOptions>()!;
        var proxies = snm.KnownProxies.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        var networks = snm.KnownNetworks.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();

        Assert.Equal(["10.0.0.5"], proxies);
        Assert.Empty(networks);
    }

    [Fact]
    public async Task GeoIpService_uses_injected_DataPaths_instead_of_relative_options_DataDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "snm-p3-geo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new DataPaths(dir);
            Directory.CreateDirectory(paths.GeoIpDir);
            await File.WriteAllTextAsync(Path.Combine(paths.GeoIpDir, "asn-country-ipv4-num.csv"), "3650009088,3650011135,JP\n");
            var options = Microsoft.Extensions.Options.Options.Create(new SnmOptions { DataDir = "./unrelated-relative-dir" });
            var geo = new GeoIpService(options, factory.Services.GetRequiredService<IHttpClientFactory>(),
                factory.Services.GetRequiredService<SettingsService>(), NullLogger<GeoIpService>.Instance, paths);

            await geo.TryLoadFromDiskAsync(default);
            Assert.True(geo.Ready);
            Assert.Equal("JP", geo.Lookup(IPAddress.Parse("217.142.185.22")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ThemeMiddleware_injects_base_inside_head_with_attributes_without_breaking_doctype()
    {
        const string html = "<!DOCTYPE html><html><head lang=\"zh\" data-theme=\"dark\"><meta charset=\"utf-8\"></head><body></body></html>";
        var injected = ThemeMiddleware.InjectBaseTag(html, "emerald");
        Assert.StartsWith("<!DOCTYPE html><html><head lang=\"zh\" data-theme=\"dark\"><base href=\"/themes/emerald/\">", injected);

        // Existing <base> with tab separator must not be duplicated.
        const string withBase = "<!DOCTYPE html><html><head><base\thref=\"/custom/\"></head></html>";
        Assert.Equal(withBase, ThemeMiddleware.InjectBaseTag(withBase, "emerald"));
    }

    [Fact]
    public async Task Admin_hub_ticket_is_single_use_and_authenticates_negotiate()
    {
        var now = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        var svc = new AdminHubTicketService(() => now);
        var expUnix = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero).ToUnixTimeSeconds();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "1"),
            new Claim(ClaimTypes.Name, "admin"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim(JwtTokenService.TokenVersionClaim, "2"),
            new Claim(JwtRegisteredClaimNames.Exp, expUnix.ToString()),
        ], "Bearer"));

        var ticket = svc.Issue(principal, out var ttl);
        Assert.StartsWith(AdminHubTicketService.TicketPrefix, ticket);
        Assert.InRange(ttl, 1, 30);

        Assert.True(svc.TryRedeem(ticket, out var uid, out var ver, out var redeemed));
        Assert.Equal(1, uid);
        Assert.Equal(2, ver);
        Assert.NotNull(redeemed);
        Assert.True(AdminSessionState.TryReadExpiry(redeemed, out var exp));
        Assert.Equal(now.AddMinutes(30), exp);

        // Second redemption must fail (single-use)
        Assert.False(svc.TryRedeem(ticket, out _, out _, out _));

        // Expired ticket must fail
        var ticket2 = svc.Issue(principal, out _);
        now = now.AddSeconds(31);
        Assert.False(svc.TryRedeem(ticket2, out _, out _, out _));

        // End-to-end HTTP check on /api/auth/hub-ticket and /hubs/admin/negotiate
        using var admin = await factory.LoginAsync();
        using var guest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync("/api/auth/hub-ticket", null)).StatusCode);

        using var ticketResp = await admin.PostAsync("/api/auth/hub-ticket", null);
        ticketResp.EnsureSuccessStatusCode();
        Assert.True(ticketResp.Headers.CacheControl!.NoStore);
        var apiTicket = (await MasterFactory.DataAsync(ticketResp)).GetProperty("ticket").GetString()!;
        Assert.StartsWith(AdminHubTicketService.TicketPrefix, apiTicket);

        // First negotiate with single-use ticket succeeds; replay fails with 401.
        using var neg1 = await guest.PostAsync($"/hubs/admin/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(apiTicket)}", null);
        Assert.Equal(HttpStatusCode.OK, neg1.StatusCode);
        using var neg2 = await guest.PostAsync($"/hubs/admin/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(apiTicket)}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, neg2.StatusCode);
    }

    [Fact]
    public async Task Agent_query_access_token_is_rejected_outside_development()
    {
        using var app = factory.WithIsolatedWebHostBuilder(b => b.UseEnvironment(Environments.Production));
        using var client = app.CreateClient();
        var login = await MasterFactory.DataAsync(await client.PostAsJsonAsync("/api/auth/login", new { username = MasterFactory.AdminUser, password = MasterFactory.AdminPassword }));
        client.DefaultRequestHeaders.Authorization = new("Bearer", login.GetProperty("accessToken").GetString());
        var created = await MasterFactory.DataAsync(await client.PostAsJsonAsync("/api/nodes", new { publicName = "p3-agent-auth" }));
        var agentKey = created.GetProperty("agentKey").GetString()!;

        using var anon = app.CreateClient();
        // Query string ?access_token= must be rejected in Production.
        using var queryResp = await anon.PostAsync($"/hubs/agent/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(agentKey)}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, queryResp.StatusCode);

        // Header X-SNM-Agent-Key succeeds in Production.
        using var req = new HttpRequestMessage(HttpMethod.Post, "/hubs/agent/negotiate?negotiateVersion=1");
        req.Headers.Add(ProtocolConstants.AgentKeyHeader, agentKey);
        using var headerResp = await anon.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, headerResp.StatusCode);
    }

    [Fact]
    public async Task Install_script_rejects_disabled_node_and_stores_hashed_token()
    {
        using var admin = await factory.LoginAsync();
        using var guest = factory.CreateClient();
        await admin.PatchJsonAsync("/api/settings", new { site = new { publicBaseUrl = "https://p3.test" }, agent = new { releaseBaseUrl = "https://p3.test/releases" } });

        var node = await MasterFactory.DataAsync(await admin.PostAsJsonAsync("/api/nodes", new { publicName = "p3-install-hash" }));
        var id = node.GetProperty("id").GetInt32();

        var issued = await MasterFactory.DataAsync(await admin.GetAsync($"/api/nodes/{id}/install-script"));
        var plainToken = issued.GetProperty("token").GetString()!;
        var expectedHash = Tokens.Sha256Base64Url(plainToken);
        Assert.NotEqual(plainToken, expectedHash);

        // Database stores only the SHA-256 hash, never plaintext.
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = await db.InstallTokens.Where(x => x.NodeId == id).OrderByDescending(x => x.Id).FirstAsync();
            Assert.Equal(expectedHash, row.Token);
            Assert.DoesNotContain(plainToken, row.Token);
        }

        // Plaintext token fetches the script; raw DB hash must NOT work.
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync($"/install/{plainToken}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync($"/install/{expectedHash}")).StatusCode);

        // Disabling the node blocks both issuing and rendering install scripts.
        (await admin.PatchJsonAsync($"/api/nodes/{id}", new { enabled = false })).EnsureSuccessStatusCode();
        using var disabledIssue = await admin.GetAsync($"/api/nodes/{id}/install-script");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, disabledIssue.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync($"/install/{plainToken}")).StatusCode);
    }

    private sealed class SimpleFactory(DbContextOptions<SnmDbContext> opts) : IDbContextFactory<SnmDbContext>
    {
        public SnmDbContext CreateDbContext() => new(opts);
    }

    private sealed class DummyHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
