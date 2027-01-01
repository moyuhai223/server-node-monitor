using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Alerting;
using SNM.Master.Api;
using SNM.Master.Api.Endpoints;
using SNM.Master.Auth;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Options;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public sealed class P0SecurityConsistencyTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    private static async Task<(HttpClient Client, string AccessToken, string RefreshToken)> LoginIsolatedAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { username = MasterFactory.AdminUser, password = MasterFactory.AdminPassword });
        resp.EnsureSuccessStatusCode();
        var data = await MasterFactory.DataAsync(resp);
        var access = data.GetProperty("accessToken").GetString()!;
        Assert.False(data.TryGetProperty("refreshToken", out _));
        var refresh = MasterFactory.RefreshFromCookie(resp);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        return (client, access, refresh);
    }

    // ------------------------------------------------------------------ P0-1: Auth Cookie & Security Headers

    [Fact]
    public async Task Login_SetsHttpOnlyRefreshCookie_AndRefreshWorksFromCookieWithoutBody()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        using var client = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });

        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = MasterFactory.AdminUser, password = MasterFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        Assert.True(login.Headers.TryGetValues("Set-Cookie", out var cookies));
        var setCookie = string.Join("; ", cookies);
        Assert.Contains($"{AuthEndpoints.RefreshCookieName}=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/auth", setCookie, StringComparison.OrdinalIgnoreCase);

        var refresh = await client.PostAsJsonAsync("/api/auth/refresh", new { });
        refresh.EnsureSuccessStatusCode();
        var refreshed = await MasterFactory.DataAsync(refresh);
        var refreshedAccess = refreshed.GetProperty("accessToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(refreshedAccess));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refreshedAccess);
        var logout = await client.PostAsJsonAsync("/api/auth/logout", new { });
        logout.EnsureSuccessStatusCode();

        var afterLogout = await client.PostAsJsonAsync("/api/auth/refresh", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    public async Task SecurityHeaders_ArePresent_AndFrameGuardAppliesToApiAndAdmin()
    {
        using var client = await factory.LoginAsync();
        var apiResp = await client.GetAsync("/api/user/detail");
        apiResp.EnsureSuccessStatusCode();
        Assert.Equal("nosniff", apiResp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", apiResp.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", apiResp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", apiResp.Headers.GetValues("Content-Security-Policy").Single());

        var pubResp = await client.GetAsync("/");
        pubResp.EnsureSuccessStatusCode();
        Assert.Equal("nosniff", pubResp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", pubResp.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("default", pubResp.Headers.GetValues("X-SNM-Theme").Single());
        Assert.Equal("SAMEORIGIN", pubResp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'self'", pubResp.Headers.GetValues("Content-Security-Policy").Single());

        using var adminResp = await client.GetAsync("/admin/");
        Assert.Equal("DENY", adminResp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", adminResp.Headers.GetValues("Content-Security-Policy").Single());

        using var otherTheme = await client.GetAsync("/themes/minimal/");
        otherTheme.EnsureSuccessStatusCode();
        Assert.False(otherTheme.Headers.Contains("X-Frame-Options"));
    }

    // ------------------------------------------------------------------ P0-2: Webhook SSRF, Headers, Secret Wipe, Bounded Response

    [Theory]
    [InlineData("http://127.0.0.1:8080/hook")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.5/hook")]
    [InlineData("http://localhost:9000/hook")]
    public async Task Webhook_RejectsPrivateAndLoopbackTargetsByDefault(string url)
    {
        using var client = await factory.LoginAsync();
        var resp = await client.PostAsJsonAsync("/api/settings/channels", new
        {
            name = "ssrf-test",
            type = "webhook",
            enabled = true,
            config = new { url, format = "generic" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public void OutboundHttpGuard_HonorsAllowPrivateAndAllowedCidrs()
    {
        var defaultOpts = new SnmOptions.WebhookOptions();
        Assert.False(OutboundHttpGuard.IsUrlHostAllowed(new Uri("http://10.1.2.3/hook"), defaultOpts));
        Assert.True(OutboundHttpGuard.IsUrlHostAllowed(new Uri("https://8.8.8.8/hook"), defaultOpts));

        var cidrOpts = new SnmOptions.WebhookOptions { AllowedCidrs = ["10.1.0.0/16"] };
        Assert.True(OutboundHttpGuard.IsUrlHostAllowed(new Uri("http://10.1.2.3/hook"), cidrOpts));
        Assert.False(OutboundHttpGuard.IsUrlHostAllowed(new Uri("http://10.2.2.3/hook"), cidrOpts));

        var allowAll = new SnmOptions.WebhookOptions { AllowPrivate = true };
        Assert.True(OutboundHttpGuard.IsUrlHostAllowed(new Uri("http://127.0.0.1/hook"), allowAll));
    }

    [Fact]
    public async Task Webhook_BlocksDangerousHeaders_MasksCustomHeaders_AndClearsSecretsOnUrlChange()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var (client, _, _) = await LoginIsolatedAsync(app);
        using var clientScope = client;

        var blockedHost = await client.PostAsJsonAsync("/api/settings/channels", new
        {
            name = "bad-hdr-host",
            type = "webhook",
            config = new { url = "https://hooks.example.com/a", headers = new Dictionary<string, string> { ["Host"] = "spoof.internal" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, blockedHost.StatusCode);

        var blockedSnm = await client.PostAsJsonAsync("/api/settings/channels", new
        {
            name = "bad-hdr-snm",
            type = "webhook",
            config = new { url = "https://hooks.example.com/a", headers = new Dictionary<string, string> { ["X-SNM-Signature"] = "forged" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, blockedSnm.StatusCode);

        var created = await client.PostAsJsonAsync("/api/settings/channels", new
        {
            name = "good-hook",
            type = "webhook",
            config = new
            {
                url = "https://hooks.example.com/a",
                secret = "top-secret-value",
                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret-tok", ["X-Custom-Token"] = "hdr-secret" },
            },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdData = await MasterFactory.DataAsync(created);
        var id = createdData.GetProperty("id").GetInt32();
        Assert.Equal("****", createdData.GetProperty("config").GetProperty("secret").GetString());
        Assert.Equal("****", createdData.GetProperty("config").GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("****", createdData.GetProperty("config").GetProperty("headers").GetProperty("X-Custom-Token").GetString());

        // Changing URL must wipe both stored secret and stored custom headers so credentials cannot be exfiltrated.
        var moved = await client.PatchAsJsonAsync($"/api/settings/channels/{id}", new
        {
            config = new { url = "https://evil.example.net/steal" },
        });
        moved.EnsureSuccessStatusCode();

        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = await db.NotificationChannels.AsNoTracking().SingleAsync(c => c.Id == id);
        using var cfgDoc = JsonDocument.Parse(row.ConfigJson);
        Assert.False(cfgDoc.RootElement.TryGetProperty("secret", out _));
        Assert.False(cfgDoc.RootElement.TryGetProperty("headers", out _));
    }

    [Fact]
    public async Task OutboundHttpGuard_ReadBoundedAsync_TruncatesOversizedBody()
    {
        var oversized = new string('A', OutboundHttpGuard.MaxResponseBytes * 4);
        using var content = new StringContent(oversized, Encoding.UTF8, "text/plain");
        var body = await OutboundHttpGuard.ReadBoundedAsync(content, OutboundHttpGuard.MaxResponseBytes, CancellationToken.None);
        Assert.Equal(OutboundHttpGuard.MaxResponseBytes, body.Length);
    }

    // ------------------------------------------------------------------ P0-3: Revocation (Password Change, Replay, AdminHub Exp, Agent Dormant Sockets)

    [Fact]
    public async Task PasswordChange_IncrementsTokenVersion_RevokesOldAccessToken_AndReturnsFreshToken()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var (client, oldAccess, _) = await LoginIsolatedAsync(app);
        using var clientScope = client;

        var change = await client.PostAsJsonAsync("/api/auth/password", new
        {
            oldPassword = MasterFactory.AdminPassword,
            newPassword = "new-strong-password-456",
        });
        change.EnsureSuccessStatusCode();
        var data = await MasterFactory.DataAsync(change);
        var freshAccess = data.GetProperty("accessToken").GetString()!;
        Assert.NotEqual(oldAccess, freshAccess);

        using var oldClient = app.CreateClient();
        oldClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldAccess);
        var denied = await oldClient.GetAsync("/api/user/detail");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var newClient = app.CreateClient();
        newClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", freshAccess);
        var ok = await newClient.GetAsync("/api/user/detail");
        ok.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task RefreshReplay_IncrementsTokenVersion_AndRevokesActiveAccessToken()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var (client, _, firstRefresh) = await LoginIsolatedAsync(app);
        using var clientScope = client;

        var rotated = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = firstRefresh });
        rotated.EnsureSuccessStatusCode();
        var rotatedData = await MasterFactory.DataAsync(rotated);
        var secondAccess = rotatedData.GetProperty("accessToken").GetString()!;

        // Replay the already-rotated first refresh token.
        var replay = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = firstRefresh });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        // Even the newer access token must now be invalid because TokenVersion was bumped.
        using var probe = app.CreateClient();
        probe.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secondAccess);
        var afterReplay = await probe.GetAsync("/api/user/detail");
        Assert.Equal(HttpStatusCode.Unauthorized, afterReplay.StatusCode);
    }

    [Fact]
    public void AdminSessionState_AbortsConnectionsWhoseJwtHasExpired()
    {
        var now = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        var state = new AdminSessionState(() => now);
        state.ObserveVersion(1, 1);
        var aborted = false;
        Assert.True(state.TryRegister("conn-1", 1, 1, now.AddMinutes(5), () => aborted = true));
        Assert.True(state.IsCurrentConnection("conn-1"));
        Assert.Equal(["conn-1"], state.Recipients());

        now = now.AddMinutes(6);
        Assert.Empty(state.Recipients());
        Assert.True(aborted);
        Assert.False(state.IsCurrentConnection("conn-1"));
    }

    [Fact]
    public void AgentConnectionTracker_AbortAllForNode_AbortsDormantUnregisteredConnections()
    {
        var tracker = new AgentConnectionTracker();
        var c1 = new StubHubCallerContext("dormant-1");
        var c2 = new StubHubCallerContext("dormant-2");
        var other = new StubHubCallerContext("other-node");
        tracker.Add(7, c1);
        tracker.Add(7, c2);
        tracker.Add(8, other);

        tracker.AbortAllForNode(7);

        Assert.True(c1.Aborted);
        Assert.True(c2.Aborted);
        Assert.False(other.Aborted);
        Assert.Equal(1, tracker.Count);
    }

    // ------------------------------------------------------------------ P0-4: InstallScript Host Validation & Theme Zip Bomb

    [Fact]
    public void InstallScriptService_IgnoresSpoofedForwardedHeaders_AndSupportsIpv6Host()
    {
        using var app = factory.WithIsolatedWebHostBuilder(b => b.UseSetting("Snm:PublicBaseUrl", ""));
        var svc = app.Services.GetRequiredService<InstallScriptService>();

        // Localhost/loopback with spoofed X-Forwarded-Host must still be rejected.
        var spoofed = new DefaultHttpContext();
        spoofed.Request.Scheme = "http";
        spoofed.Request.Host = new HostString("127.0.0.1", 5000);
        spoofed.Request.Headers["X-Forwarded-Host"] = "evil.example.com";
        spoofed.Request.Headers["X-Forwarded-Proto"] = "https";
        Assert.Throws<ApiException>(() => svc.ResolveBaseUrl(spoofed.Request));

        // Loopback IPv6 must be rejected.
        var v6Loopback = new DefaultHttpContext();
        v6Loopback.Request.Scheme = "https";
        v6Loopback.Request.Host = new HostString("[::1]", 8443);
        Assert.Throws<ApiException>(() => svc.ResolveBaseUrl(v6Loopback.Request));

        // Public IPv6 with port must be accepted and preserved.
        var v6Public = new DefaultHttpContext();
        v6Public.Request.Scheme = "https";
        v6Public.Request.Host = new HostString("[2001:4860:4860::8888]", 8443);
        Assert.Equal("https://[2001:4860:4860::8888]:8443", svc.ResolveBaseUrl(v6Public.Request));
    }

    [Fact]
    public async Task ThemeService_RejectsArchiveWhoseDecompressedBytesExceedMaxUploadBytes()
    {
        using var app = factory.WithIsolatedWebHostBuilder(b => b.UseSetting("Snm:Themes:MaxUploadBytes", "4096"));
        var themes = app.Services.GetRequiredService<ThemeService>();

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = zip.CreateEntry("theme.json");
            await using (var sw = new StreamWriter(manifest.Open()))
                await sw.WriteAsync("""{"id":"bomb-test","name":"Bomb","version":"1.0.0","entry":"index.html","sdk":1}""");

            var entry = zip.CreateEntry("index.html", CompressionLevel.SmallestSize);
            await using (var s = entry.Open())
                await s.WriteAsync(new byte[32 * 1024]); // compresses to <200 bytes, expands to 32 KiB > 4 KiB
        }
        Assert.True(ms.Length < 4096);
        ms.Position = 0;

        await Assert.ThrowsAsync<ApiException>(() => themes.InstallAsync(ms, CancellationToken.None));
    }

    // ------------------------------------------------------------------ P0-5: Non-Resurrecting NodeRegistry & Ingest

    [Fact]
    public async Task NodeRegistry_And_Ingest_NeverResurrectDeletedNode()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var nodes = app.Services.GetRequiredService<NodeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var ingest = app.Services.GetRequiredService<NodeIngestService>();

        var created = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"ephemeral-node"}""").RootElement, CancellationToken.None);
        var runtime = registry.Get(created.Id)!;
        var staleMeta = runtime.Meta;
        lock (runtime.Sync) { runtime.ConnectionId = "conn-live"; runtime.Registered = true; }

        await nodes.DeleteAsync(created.Id, CancellationToken.None);

        Assert.Null(registry.Get(created.Id));
        Assert.False(registry.TryUpdate(staleMeta));
        Assert.Null(registry.Get(created.Id));
        Assert.False(registry.TryGetByKey(staleMeta.AgentKey, out _));

        var drop = await ingest.StatusAsync(runtime, new StatusReportDto { UptimeSec = 100, NetIfs = "eth0" }, "conn-live", DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(DropReason.StaleConnection, drop);
        Assert.Null(registry.Get(created.Id));

        await Assert.ThrowsAsync<HubException>(() => ingest.RegisterAsync(
            runtime,
            new RegisterDto { ProtocolVersion = ProtocolConstants.ProtocolVersion, UptimeSec = 100, NetIfs = "eth0" },
            new StubHubCallerContext("conn-late"),
            IPAddress.Parse("1.2.3.4"),
            DateTime.UtcNow,
            CancellationToken.None));
        Assert.Null(registry.Get(created.Id));
    }

    // ------------------------------------------------------------------ P0-6: Backward Clock & Global TimeZone Traffic Protection

    [Fact]
    public void TrafficEngine_EnsurePeriod_PreservesCountersOnBackwardDateOrPeriodJump()
    {
        var rt = new TrafficRuntime
        {
            Day = new DateOnly(2026, 12, 16),
            DayRx = 500,
            DayTx = 700,
            PeriodStart = new DateOnly(2026, 12, 1),
            PeriodEnd = new DateOnly(2027, 1, 1),
            PerRx = 5000,
            PerTx = 7000,
        };

        // Backward day jump within same month
        TrafficEngine.EnsurePeriod(rt, new DateOnly(2026, 12, 15), 1);
        Assert.Equal(new DateOnly(2026, 12, 16), rt.Day);
        Assert.Equal(500, rt.DayRx);
        Assert.Equal(700, rt.DayTx);
        Assert.Empty(rt.PendingDays);

        // Backward period jump into previous month
        TrafficEngine.EnsurePeriod(rt, new DateOnly(2026, 11, 30), 1);
        Assert.Equal(new DateOnly(2026, 12, 1), rt.PeriodStart);
        Assert.Equal(5000, rt.PerRx);
        Assert.Equal(7000, rt.PerTx);
        Assert.Empty(rt.PendingClosed);
    }

    [Fact]
    public async Task GlobalSiteTimeZoneChange_MigratesInheritedNodes_AndPreservesExistingDailyHistory()
    {
        using var app = factory.WithIsolatedWebHostBuilder(_ => { });
        var (client, _, _) = await LoginIsolatedAsync(app);
        using var clientScope = client;

        var nodes = app.Services.GetRequiredService<NodeService>();
        var registry = app.Services.GetRequiredService<NodeRegistry>();
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>();

        // Create a node that inherits site.timeZone (TimeZoneId == null).
        var created = await nodes.CreateAsync(JsonDocument.Parse("""{"publicName":"tz-inherit-node"}""").RootElement, CancellationToken.None);
        var rt = registry.Get(created.Id)!;
        Assert.Null(rt.Meta.TimeZoneId);

        // Pick a target timezone whose local date is <= current date and seed historical daily traffic for its today.
        var targetTzId = "Pacific/Honolulu";
        var targetTz = BillingPeriod.ResolveTimeZone(null, targetTzId);
        var targetToday = BillingPeriod.LocalToday(DateTime.UtcNow, targetTz);
        var futureDay = targetToday.AddDays(1);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var existing = await db.TrafficDaily.FindAsync(created.Id, targetToday);
            if (existing is null)
                db.TrafficDaily.Add(new TrafficDaily { NodeId = created.Id, Date = targetToday, RxBytes = 123_456, TxBytes = 654_321, UpdatedAt = DateTime.UtcNow });
            else
            {
                existing.RxBytes = 123_456;
                existing.TxBytes = 654_321;
            }
            await db.SaveChangesAsync();
        }

        lock (rt.Sync)
        {
            rt.Traffic.Day = futureDay;
            rt.Traffic.DayRx = 999;
            rt.Traffic.DayTx = 888;
            rt.Traffic.Dirty = true;
        }

        var patch = await client.PatchAsJsonAsync("/api/settings", new { site = new { timeZone = targetTzId } });
        patch.EnsureSuccessStatusCode();

        // In-memory runtime must have migrated to targetToday and reloaded the existing historical total instead of zeroing.
        lock (rt.Sync)
        {
            Assert.Equal(targetToday, rt.Traffic.Day);
            Assert.Equal(123_456, rt.Traffic.DayRx);
            Assert.Equal(654_321, rt.Traffic.DayTx);
        }

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var hist = await db.TrafficDaily.AsNoTracking().SingleAsync(x => x.NodeId == created.Id && x.Date == targetToday);
            Assert.Equal(123_456, hist.RxBytes);
            Assert.Equal(654_321, hist.TxBytes);

            var flushedFuture = await db.TrafficDaily.AsNoTracking().SingleAsync(x => x.NodeId == created.Id && x.Date == futureDay);
            Assert.Equal(999, flushedFuture.RxBytes);
            Assert.Equal(888, flushedFuture.TxBytes);
        }
    }

    private sealed class StubHubCallerContext(string connectionId) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId { get; } = connectionId;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }
}
