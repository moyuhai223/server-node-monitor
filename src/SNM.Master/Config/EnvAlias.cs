namespace SNM.Master.Config;

/// <summary>
/// Friendly SNM_* environment variables mapped onto the "Snm" configuration section (docs/DEPLOY.md).
/// Added after the standard environment provider so they take precedence over Snm__* names.
/// </summary>
public static class EnvAlias
{
    private static readonly (string Env, string Key)[] Scalars =
    [
        ("SNM_LISTEN", "Snm:Listen"),
        ("SNM_DATA_DIR", "Snm:DataDir"),
        ("SNM_PUBLIC_BASE_URL", "Snm:PublicBaseUrl"),
        ("SNM_FORWARD_LIMIT", "Snm:ForwardLimit"),
        ("SNM_TIMEZONE", "Snm:TimeZone"),
        ("SNM_ADMIN_ORIGIN", "Snm:AdminOrigin"),
        ("SNM_TRUST_SAME_ORIGIN_THEMES", "Snm:TrustSameOriginThemes"),
        ("SNM_ADMIN_USER", "Snm:Admin:User"),
        ("SNM_ADMIN_PASSWORD", "Snm:Admin:Password"),
        ("SNM_JWT_SECRET", "Snm:Jwt:Secret"),
        ("SNM_GEOIP_ENABLED", "Snm:GeoIp:Enabled"),
        ("SNM_GEOIP_BASE_URL", "Snm:GeoIp:BaseUrl"),
        ("SNM_GEOIP_DATASET", "Snm:GeoIp:Dataset"),
        ("SNM_WEBHOOK_ALLOW_PRIVATE", "Snm:Webhook:AllowPrivate"),
        ("SNM_LOG_LEVEL", "Logging:LogLevel:Default"),
    ];

    private static readonly (string Env, string Key)[] Lists =
    [
        ("SNM_KNOWN_PROXIES", "Snm:KnownProxies"),
        ("SNM_KNOWN_NETWORKS", "Snm:KnownNetworks"),
        ("SNM_WEBHOOK_ALLOWED_CIDRS", "Snm:Webhook:AllowedCidrs"),
    ];

    public static IEnumerable<KeyValuePair<string, string?>> Read(Func<string, string?> getEnv, IConfiguration? existing = null)
    {
        foreach (var (env, key) in Scalars)
        {
            var v = getEnv(env);
            // Preserve the password exactly: SeedAsync rejects whitespace instead of silently changing it.
            if (env == "SNM_ADMIN_PASSWORD" && v is not null) yield return new(key, v);
            else if (!string.IsNullOrWhiteSpace(v)) yield return new(key, v.Trim());
        }

        foreach (var (env, key) in Lists)
        {
            var v = getEnv(env);
            if (v is null) continue;
            var parts = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // Clear inherited entries from lower-precedence providers (e.g. appsettings.json defaults) beyond the new list length.
            if (existing is not null)
            {
                foreach (var child in existing.GetSection(key).GetChildren())
                {
                    if (!int.TryParse(child.Key, out var idx) || idx < 0 || idx >= parts.Length)
                        yield return new($"{key}:{child.Key}", null);
                }
            }
            for (var i = 0; i < parts.Length; i++) yield return new($"{key}:{i}", parts[i]);
        }
    }
}
