using SNM.Master.Options;

namespace SNM.Master.Api;

/// <summary>Enforce the split before static files, theme resolution, hub negotiation and API routing.</summary>
public sealed class OriginBoundary
{
    private readonly Uri? _admin;
    private readonly Uri? _dashboard;
    public string ThemeOrigin => _dashboard?.GetLeftPart(UriPartial.Authority) ?? "";
    public bool AllowUploads { get; }

    public OriginBoundary(SnmOptions config)
    {
        if (!string.IsNullOrWhiteSpace(config.AdminOrigin))
        {
            _admin = Parse(config.AdminOrigin, "SNM_ADMIN_ORIGIN");
            _dashboard = Parse(config.PublicBaseUrl, "SNM_PUBLIC_BASE_URL");
            if (_admin.IdnHost.Equals(_dashboard.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Dashboard and administration require different hosts, not just different ports.");
        }
        AllowUploads = _admin is not null || config.TrustSameOriginThemes;
    }

    private static Uri Parse(string input, string key)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Host.EndsWith('.') || !string.Equals(input.TrimEnd('/'), uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{key} must be a canonical HTTPS origin without path, user info, query or fragment.");
        return uri;
    }

    private static bool Matches(HttpRequest req, Uri origin) => req.IsHttps &&
        string.Equals(req.Host.Host, origin.Host, StringComparison.OrdinalIgnoreCase) && (req.Host.Port ?? 443) == origin.Port;

    public int Reject(HttpRequest request)
    {
        var path = request.Path;
        if (path == "/healthz") return 0; // local container health checks do not use the public host
        var sensitive = path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs/admin");
        if (_admin is null || _dashboard is null)
        {
            // In single-host mode, reject cross-site browser API requests without breaking a local reverse proxy.
            var site = request.Headers["Sec-Fetch-Site"];
            if (sensitive && (site == "cross-site" || site == "same-site")) return StatusCodes.Status403Forbidden;
            return 0;
        }
        if (Matches(request, _admin))
        {
            if (!sensitive && !path.StartsWithSegments("/admin")) return StatusCodes.Status404NotFound;
            // SameSite alone does not separate sibling subdomains. Non-browser clients may omit Origin.
            if (sensitive && request.Headers.TryGetValue("Origin", out var origin) &&
                (origin.Count != 1 || !string.Equals(origin[0], _admin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
                return StatusCodes.Status403Forbidden;
            return 0;
        }
        if (!Matches(request, _dashboard)) return StatusCodes.Status404NotFound;
        if (path.StartsWithSegments("/admin") || (sensitive && path != "/api/health")) return StatusCodes.Status404NotFound;
        return 0;
    }
}
