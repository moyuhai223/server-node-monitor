using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SNM.Master.Services;

namespace SNM.Master.Tests;

/// <summary>One master per test class: temp data directory, GeoIP disabled, fixed admin password.</summary>
public sealed class MasterFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string AdminUser = "admin";
    public const string AdminPassword = "test-password-123";

    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "snm-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Snm:DataDir", DataDir);
        builder.UseSetting("Snm:GeoIp:Enabled", "false");
        // Existing theme management tests exercise explicit trusted single-origin mode.
        builder.UseSetting("Snm:TrustSameOriginThemes", "true");
        builder.UseSetting("Snm:Admin:User", AdminUser);
        builder.UseSetting("Snm:Admin:Password", AdminPassword);
        builder.UseSetting("Snm:PublicBaseUrl", "https://m.test");
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        // built-in themes straight from the source tree so the tests do not need scripts/build-web.sh
        builder.UseSetting("Snm:Themes:BuiltInDir", FindRepoDir("web", "themes"));
    }

    public WebApplicationFactory<Program> WithIsolatedWebHostBuilder(Action<IWebHostBuilder> configure) => WithWebHostBuilder(builder =>
    {
        // A second Master must own a different database, just as in a real deployment.
        builder.UseSetting("Snm:DataDir", Path.Combine(DataDir, "child-" + Guid.NewGuid().ToString("N")));
        configure(builder);
    });

    private static string FindRepoDir(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine([dir.FullName, .. parts]);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(string.Join('/', parts));
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(DataDir);
        _ = Server;
        await Services.GetRequiredService<StartupInitializer>().EnsureInitializedAsync(CancellationToken.None);
    }

    Task IAsyncLifetime.DisposeAsync()
    {
        Dispose();
        try { Directory.Delete(DataDir, true); } catch { /* best effort */ }
        return Task.CompletedTask;
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<HttpClient> LoginAsync()
    {
        var client = CreateClient();
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { username = AdminUser, password = AdminPassword });
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var token = doc.GetProperty("data").GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static string RefreshFromCookie(HttpResponseMessage response)
    {
        var prefix = SNM.Master.Api.Endpoints.AuthEndpoints.RefreshCookieName + "=";
        var header = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(prefix, StringComparison.Ordinal));
        return header.Split(';')[0][prefix.Length..];
    }

    public static async Task<JsonElement> DataAsync(HttpResponseMessage resp)
    {
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return doc.GetProperty("data");
    }
}

public static class HttpExtensions
{
    public static Task<HttpResponseMessage> PatchJsonAsync(this HttpClient client, string url, object body) =>
        client.PatchAsync(url, JsonContent.Create(body));
}
