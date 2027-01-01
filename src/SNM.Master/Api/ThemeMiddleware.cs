using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using SNM.Master.Services;

namespace SNM.Master.Api;

/// <summary>
/// Serves public-dashboard themes: the active theme at "/" and every installed theme at "/themes/{id}/" (used for previews).
/// Themes reference their own files relatively and the shared SDK bundles absolutely under /vendor/, so both mounts work.
/// </summary>
public sealed class ThemeMiddleware(RequestDelegate next, ThemeService themes)
{
    private static readonly string[] Reserved = ["/api", "/hubs", "/admin", "/vendor", "/install", "/healthz"];
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private static readonly Regex HeadOpenTag = new(@"<head(?:\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BaseTag = new(@"<base\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string InjectBaseTag(string html, string themeId)
    {
        if (BaseTag.IsMatch(html)) return html;
        var baseTag = $"<base href=\"/themes/{themeId}/\">";
        var match = HeadOpenTag.Match(html);
        return match.Success ? html.Insert(match.Index + match.Length, baseTag) : baseTag + html;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)) { await next(ctx); return; }
        var path = ctx.Request.Path.Value ?? "/";
        foreach (var r in Reserved)
        {
            if (path.StartsWith(r, StringComparison.OrdinalIgnoreCase) && (path.Length == r.Length || path[r.Length] == '/')) { await next(ctx); return; }
        }

        ThemeInfo? theme;
        string rel;
        if (path.StartsWith("/themes/", StringComparison.OrdinalIgnoreCase) || string.Equals(path, "/themes", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2) { await next(ctx); return; }
            theme = themes.Get(segments[1]);
            if (theme is null) { await next(ctx); return; }
            if (segments.Length == 2 && !path.EndsWith('/'))
            {
                ctx.Response.Redirect(path + "/" + ctx.Request.QueryString, permanent: false);
                return;
            }
            rel = string.Join('/', segments.Skip(2));
        }
        else
        {
            theme = themes.Active;
            if (theme is null) { await next(ctx); return; }
            rel = path.TrimStart('/');
        }

        if (!ThemeService.TryMapFile(theme, rel, out var file))
        {
            // A same-ID upload is a complete replacement, not a merge with wwwroot/themes/<id>.
            if (path.StartsWith("/themes/", StringComparison.OrdinalIgnoreCase)) { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return; }
            await next(ctx); return;
        }

        if (!ContentTypes.TryGetContentType(file, out var contentType)) contentType = "application/octet-stream";
        if (contentType.StartsWith("text/", StringComparison.Ordinal) || contentType.Contains("javascript") || contentType.Contains("json") || contentType.Contains("svg"))
            contentType += "; charset=utf-8";
        // Root mount: the entry page gets <base href="/themes/{id}/"> injected so every relative asset resolves to a
        // per-theme URL. Themes therefore never share cached URLs, and switching themes is just a reload.
        var mounted = path.StartsWith("/themes/", StringComparison.OrdinalIgnoreCase);
        var isEntry = contentType.StartsWith("text/html", StringComparison.Ordinal) && (rel.Length == 0 || string.Equals(rel, theme.Entry, StringComparison.OrdinalIgnoreCase));
        // Apply framing policy in HTTP headers, including on HEAD / 304. Meta CSP cannot set frame-ancestors.
        // Keep existing third-party theme integrations independent of the default dashboard.
        if (theme.Id == ThemeService.DefaultId && contentType.StartsWith("text/html", StringComparison.Ordinal))
        {
            var headers = ctx.Response.Headers;
            headers.Append("Content-Security-Policy", "frame-ancestors 'self'; base-uri 'self'; object-src 'none'; form-action 'none'");
            headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=(), payment=(), usb=(), fullscreen=(self)");
        }
        var info = new FileInfo(file);
        var etag = $"\"{theme.Id}-{theme.CacheGeneration:N}-{(mounted ? "m" : "r")}-{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"";
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.LastModified = info.LastWriteTimeUtc.ToString("R");
        ctx.Response.Headers.CacheControl = "no-cache"; // same-ID upgrades keep the same CSS, JS and image URLs
        ctx.Response.Headers["X-SNM-Theme"] = theme.Id;
        var inm = ctx.Request.Headers.IfNoneMatch;
        if (inm.Count > 0 && inm.Any(v => v is not null && v.Split(',').Select(x => x.Trim()).Contains(etag)))
        {
            ctx.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        ctx.Response.ContentType = contentType;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        if (isEntry && !mounted)
        {
            var html = InjectBaseTag(await File.ReadAllTextAsync(file, ctx.RequestAborted), theme.Id);
            await ctx.Response.WriteAsync(html, ctx.RequestAborted);
            return;
        }
        await ctx.Response.SendFileAsync(file, ctx.RequestAborted);
    }
}
