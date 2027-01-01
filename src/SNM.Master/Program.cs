using System.Net;
using Microsoft.AspNetCore.SignalR;
using System.Threading.RateLimiting;
using MessagePack;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using SNM.Contracts;
using SNM.Master.Alerting;
using SNM.Master.Api;
using SNM.Master.Api.Endpoints;
using SNM.Master.Auth;
using SNM.Master.Background;
using SNM.Master.Config;
using SNM.Master.Data;
using SNM.Master.Hubs;
using SNM.Master.Options;
using SNM.Master.Runtime;
using SNM.Master.Services;

try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (Exception ex) when (ex is IOException or System.Security.SecurityException) { }

var restoreCommand = args.FirstOrDefault() == "restore";
var hostArgs = restoreCommand ? Array.Empty<string>() : args;
var builder = WebApplication.CreateBuilder(hostArgs);

// ---- 1. configuration: appsettings -> appsettings.{Env} -> env (Snm__*) -> SNM_* aliases -> command line (docs/DESIGN.md 5-6)
builder.Configuration.AddInMemoryCollection(EnvAlias.Read(Environment.GetEnvironmentVariable, builder.Configuration));
builder.Configuration.AddCommandLine(hostArgs);
var snm = builder.Configuration.GetSection(SnmOptions.Section).Get<SnmOptions>() ?? new SnmOptions();
NormalizeSnmLists(snm, builder.Configuration);
builder.Services.Configure<SnmOptions>(builder.Configuration.GetSection(SnmOptions.Section));
builder.Services.PostConfigure<SnmOptions>(o => NormalizeSnmLists(o, builder.Configuration));

// ---- 2. options validation + data directories
var paths = new DataPaths(Path.IsPathRooted(snm.DataDir) ? snm.DataDir : Path.Combine(builder.Environment.ContentRootPath, snm.DataDir));
if (restoreCommand) { Environment.ExitCode = RestoreCommand.Run(args[1..], paths.DataDir); return; }
Directory.CreateDirectory(paths.DataDir);
using var databaseLease = OfflineRestore.Acquire(paths);
var restoreGuard = new OfflineRestore(paths);
using var bootTrial = restoreGuard.GuardBoot();
Directory.CreateDirectory(paths.GeoIpDir);
Directory.CreateDirectory(paths.BackupsDir);
var listenUrls = snm.Listen.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (listenUrls.Length == 0) throw new InvalidOperationException("Snm:Listen must contain at least one URL");
foreach (var url in listenUrls)
{
    if (!Uri.TryCreate(url, UriKind.Absolute, out _)) throw new InvalidOperationException($"Snm:Listen contains an invalid URL: {url}");
}
builder.WebHost.UseUrls(listenUrls);

// ---- 3. logging
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff ";
    o.UseUtcTimestamp = true;
});
builder.Host.UseSystemd();

// ---- 4. services
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(new OriginBoundary(snm));
builder.Services.AddSingleton<StartupInitializer>();
builder.Services.AddHostedService<StartupHostedService>();
builder.Services.ConfigureHttpJsonOptions(o => ApiJson.Configure(o.SerializerOptions));
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

builder.Services.AddDbContextFactory<SnmDbContext>(o => o
    .UseSqlite($"Data Source={paths.DbPath}")
    .AddInterceptors(new SqlitePragmaInterceptor()));
builder.Services.AddSingleton<DbWriteLock>();

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    o.ForwardLimit = Math.Max(1, snm.ForwardLimit);
    // An empty pair of trust lists means trust-all in the forwarding middleware.
    if (snm.KnownProxies.Length == 0 && snm.KnownNetworks.Length == 0)
        o.ForwardedHeaders = ForwardedHeaders.None;
    o.KnownProxies.Clear();
    o.KnownIPNetworks.Clear();
    foreach (var p in snm.KnownProxies)
    {
        if (!IPAddress.TryParse(p, out var ip)) throw new InvalidOperationException("Invalid SNM_KNOWN_PROXIES entry");
        o.KnownProxies.Add(ip);
    }
    foreach (var n in snm.KnownNetworks)
    {
        if (!System.Net.IPNetwork.TryParse(n, out var net)) throw new InvalidOperationException("Invalid SNM_KNOWN_NETWORKS entry");
        o.KnownIPNetworks.Add(net);
    }
});

builder.Services.AddHttpClient("geoip", c =>
{
    c.Timeout = TimeSpan.FromSeconds(120);
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"snm-master/{AppInfo.ShortVersion}");
});
builder.Services.AddHttpClient("notify", c =>
{
    c.Timeout = TimeSpan.FromSeconds(60);
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"snm-master/{AppInfo.ShortVersion}");
}).ConfigurePrimaryHttpMessageHandler(() => OutboundHttpGuard.CreateNotifyHandler(snm.Webhook));

// core singletons (memory is the truth, see docs/DESIGN.md 3)
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<NodeRegistry>();
builder.Services.AddSingleton<GeoIpService>();
builder.Services.AddSingleton<NodeCountryService>();
builder.Services.AddSingleton<AgentConnectionTracker>();
builder.Services.AddSingleton<NodeIngestService>();
builder.Services.AddSingleton<LiveSnapshotBuilder>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<AdminUserService>();
builder.Services.AddSingleton<AdminSessionState>();
builder.Services.AddSingleton<AdminHubTicketService>();
builder.Services.AddSingleton<AdminLiveClients>();
builder.Services.AddSingleton<NodeService>();
builder.Services.AddSingleton<InstallScriptService>();
builder.Services.AddSingleton<DatabaseBackups>();
builder.Services.AddSingleton<ThemeService>();
builder.Services.AddSingleton<ProbeService>();
builder.Services.AddSingleton<DashboardService>();
builder.Services.AddSingleton<AlertQueryService>();
builder.Services.AddSingleton<HubStats>();

// background services (singletons so that services can talk to them)
builder.Services.AddSingleton<NotificationDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
builder.Services.AddSingleton<AlertEngine>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlertEngine>());
builder.Services.AddSingleton<MinuteFlushService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MinuteFlushService>());
builder.Services.AddHostedService<RealtimeBroadcaster>();
builder.Services.AddHostedService<HourlyRollupService>();
builder.Services.AddHostedService<DailyRollupService>();
builder.Services.AddSingleton<BackupSchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupSchedulerService>());
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddHostedService<GeoIpRefreshService>();

// authentication: JWT for admins (REST + /hubs/admin), AgentKey for probes (/hubs/agent)
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer()
    .AddScheme<AuthenticationSchemeOptions, AgentKeyAuthenticationHandler>(AgentKeyAuthenticationHandler.SchemeName, null);
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<JwtTokenService, AdminUserService, AdminHubTicketService>((o, jwt, users, hubTickets) =>
{
    o.TokenValidationParameters = jwt.ValidationParameters;
    o.MapInboundClaims = false;
    o.Events = new JwtBearerEvents
    {
        OnMessageReceived = async ctx =>
        {
            if (!ctx.Request.Path.StartsWithSegments(HubRoutes.Admin)) return;
            // WebSockets may use a short-lived one-time ticket in the URL, never a bearer JWT.
            string? raw = null;
            if (ctx.Request.Query.TryGetValue("access_token", out var q))
            {
                if (q.Count != 1 || q[0] is not { } ticket || !ticket.StartsWith(AdminHubTicketService.TicketPrefix, StringComparison.Ordinal))
                {
                    ctx.Fail("Admin hub URLs require a one-time ticket");
                    return;
                }
                raw = ticket;
            }
            if (raw is null && ctx.Request.Headers.Authorization.FirstOrDefault() is { } authHeader
                && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                raw = authHeader["Bearer ".Length..].Trim();
            }
            if (string.IsNullOrEmpty(raw)) return;
            if (raw.StartsWith(AdminHubTicketService.TicketPrefix, StringComparison.Ordinal))
            {
                if (hubTickets.TryRedeem(raw, out var userId, out var version, out var principal)
                    && await users.GetTokenVersionAsync(userId, ctx.HttpContext.RequestAborted) == version)
                {
                    ctx.Principal = principal;
                    ctx.Success();
                }
                else
                {
                    ctx.Fail("invalid or expired hub ticket");
                }
                return;
            }
            ctx.Token = raw;
        },
        OnTokenValidated = async ctx =>
        {
            if (!AdminSessionState.TryReadClaims(ctx.Principal, out var userId, out var version) ||
                await users.GetTokenVersionAsync(userId, ctx.HttpContext.RequestAborted) != version)
                ctx.Fail("token version mismatch");
        },
    };
});
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", p => p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser().RequireRole("admin"));

// rate limiting per client IP (docs/API.md 1.4)
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) => await ApiExceptionMiddleware.WriteAsync(ctx.HttpContext, 429, 429, "请求过于频繁,请稍后再试", null);
    static string Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    static RateLimitPartition<string> Fixed(string key, int permits) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        ctx.Request.Path.StartsWithSegments("/api") ? Fixed("api:" + Ip(ctx), 600) : RateLimitPartition.GetNoLimiter("none"));
    o.AddPolicy("login", ctx => Fixed("login:" + Ip(ctx), 10));
    o.AddPolicy("refresh", ctx => Fixed("refresh:" + Ip(ctx), 30));
    o.AddPolicy("install", ctx => Fixed("install:" + Ip(ctx), 30));
});

// SignalR + MessagePack on all three hubs (docs/PROTOCOL.md 4.1, 5.1)
builder.Services.AddSignalR(o =>
    {
        o.MaximumReceiveMessageSize = ProtocolConstants.MaxHubMessageBytes;
        o.ClientTimeoutInterval = TimeSpan.FromSeconds(45);
        o.KeepAliveInterval = TimeSpan.FromSeconds(15);
        o.HandshakeTimeout = TimeSpan.FromSeconds(15);
        o.MaximumParallelInvocationsPerClient = 1;
        o.EnableDetailedErrors = builder.Environment.IsDevelopment();
    })
    .AddMessagePackProtocol(o =>
    {
        // StandardResolver honours [MessagePackObject]/[Key]; UntrustedData hardens against hostile agents.
        o.SerializerOptions = MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);
    })
    .AddHubOptions<AdminHub>(o => o.AddFilter<AdminSessionFilter>())
    .AddHubOptions<PublicHub>(o => o.MaximumReceiveMessageSize = 1024);

await using var app = builder.Build();

// ---- 5. pipeline (docs/DESIGN.md 5)
app.UseForwardedHeaders();
var boundary = app.Services.GetRequiredService<OriginBoundary>();
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/install") ||
        ctx.Request.Path.StartsWithSegments("/hubs/admin")) ctx.Response.Headers.CacheControl = "no-store";
    var rejection = boundary.Reject(ctx.Request);
    if (rejection != 0)
    {
        ctx.Response.StatusCode = rejection;
        ctx.Response.Headers.CacheControl = "no-store";
        return;
    }
    await next();
});
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (ctx.Request.Path.StartsWithSegments("/admin") || ctx.Request.Path.StartsWithSegments("/api"))
    {
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
    }
    await next();
});
app.UseMiddleware<ApiExceptionMiddleware>();
app.UseStatusCodePages(async ctx =>
{
    var http = ctx.HttpContext;
    if (!http.Request.Path.StartsWithSegments("/api")) return;
    var status = http.Response.StatusCode;
    var message = status switch
    {
        401 => "未登录或登录已过期",
        403 => "无权限",
        404 => "接口不存在",
        405 => "方法不允许",
        _ => "请求失败",
    };
    await ApiExceptionMiddleware.WriteAsync(http, status, status, message, null);
});
app.UseRateLimiter();

// Public dashboard themes: the active theme at "/", every installed theme at "/themes/{id}/" (docs/THEMES.md).
app.UseMiddleware<ThemeMiddleware>();
// Development: serve the SDK bundles from web/sdk/dist so themes can be edited without rebuilding wwwroot.
var devWeb = snm.Dev.WebSourceDir.Length > 0 ? Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, snm.Dev.WebSourceDir)) : null;
if (devWeb is not null && Directory.Exists(Path.Combine(devWeb, "sdk", "dist")))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(Path.Combine(devWeb, "sdk", "dist")),
        RequestPath = "/vendor",
        OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
    });
    app.Logger.LogInformation("Serving /vendor and themes from {Dir} (development)", devWeb);
}
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var p = ctx.Context.Request.Path.Value ?? "";
        ctx.Context.Response.Headers.CacheControl = p.StartsWith("/admin/assets/", StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : "no-cache";
    },
});

// Explicit routing AFTER static files: otherwise endpoint matching (SPA fallback) shadows real files.
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapHub<AgentHub>(HubRoutes.Agent);
app.MapHub<PublicHub>(HubRoutes.Public);
app.MapHub<AdminHub>(HubRoutes.Admin);

AuthEndpoints.Map(app);
NodesEndpoints.Map(app);
AlertsEndpoints.Map(app);
SettingsEndpoints.Map(app);
BackupEndpoints.Map(app);
ThemesEndpoints.Map(app);
ProbesEndpoints.Map(app);
SystemEndpoints.Map(app);

var webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (File.Exists(Path.Combine(webRoot, "admin", "index.html")))
    app.MapFallbackToFile("/admin/{*path:nonfile}", "admin/index.html");
else
    app.MapFallback("/admin/{*path}", () => Results.Text("管理后台尚未构建:请运行 scripts/build-web.sh 后重启 Master。", "text/plain; charset=utf-8", statusCode: 404));
app.MapFallback("/api/{**path}", () => Results.Json(ApiResponse.Fail(404, "接口不存在"), ApiJson.Options, statusCode: 404));
if (app.Services.GetRequiredService<ThemeService>().Active is null)
    app.MapGet("/", () => Results.Text("Server Node Monitor: no public theme installed (run scripts/build-web.sh or upload a theme in 系统设置 → 大屏主题).", "text/plain; charset=utf-8", statusCode: 404));

// ---- 6. blocking initialisation: migrate, seed, load memory state (idempotent; also a hosted service for test hosts)
await app.Services.GetRequiredService<StartupInitializer>().EnsureInitializedAsync(app.Lifetime.ApplicationStopping);
{
    var settings = app.Services.GetRequiredService<SettingsService>().Snapshot;
    app.Logger.LogInformation("Server Node Monitor master {Version} starting: listen={Listen} dataDir={DataDir} db={DbSize:N0} bytes nodes={Nodes} timeZone={Tz} publicBaseUrl={PublicBaseUrl}",
        AppInfo.Version, snm.Listen, paths.DataDir, paths.DbSizeBytes(), app.Services.GetRequiredService<NodeRegistry>().Count, settings.TimeZoneId,
        settings.PublicBaseUrl.Length > 0 ? settings.PublicBaseUrl : "(未配置 - 安装脚本需要 site.publicBaseUrl)");
}

try
{
    await app.StartAsync();
    if (bootTrial.Pending)
    {
        // Migrations, hosted services, the listener and a query against the restored DB must all succeed.
        await using var check = await app.Services.GetRequiredService<IDbContextFactory<SnmDbContext>>().CreateDbContextAsync();
        var cn = check.Database.GetDbConnection(); await cn.OpenAsync();
        await using var query = cn.CreateCommand(); query.CommandText = "PRAGMA quick_check";
        if (!Equals(await query.ExecuteScalarAsync(), "ok")) throw new InvalidDataException("启动后的数据库健康检查失败");
        bootTrial.Accept();
    }
}
finally { if (bootTrial.Pending) await app.StopAsync(); }
await app.WaitForShutdownAsync();

static void NormalizeSnmLists(SnmOptions o, IConfiguration config)
{
    var proxiesSection = config.GetSection("Snm:KnownProxies");
    var hasProxyKey = proxiesSection.Exists() || proxiesSection.GetChildren().Any();
    o.KnownProxies = hasProxyKey
        ? o.KnownProxies.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray()
        : [.. SnmOptions.DefaultKnownProxies];
    o.KnownNetworks = o.KnownNetworks.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
    o.Webhook.AllowedCidrs = o.Webhook.AllowedCidrs.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
}

/// <summary>Exposed for WebApplicationFactory-based integration tests.</summary>
public partial class Program;
