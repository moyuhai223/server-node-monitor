using SNM.Master.Services;

namespace SNM.Master.Api.Endpoints;

/// <summary>Theme management for the public dashboard (docs/THEMES.md): list, upload (zip), delete, rescan.</summary>
public static class ThemesEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/settings/themes").RequireAuthorization("Admin");

        g.MapGet("/", (ThemeService themes) =>
        {
            var active = themes.ActiveId;
            return Results.Ok(ApiResponse.Ok(new
            {
                active,
                allowUploads = themes.AllowUploads,
                isolated = themes.ThemeOrigin.Length != 0,
                sdk = ThemeService.SupportedSdk,
                userDir = themes.UserDir,
                items = themes.All.Select(t => t.ToDto(t.Id == active, themes.ThemeOrigin)).ToArray(),
            }));
        });

        g.MapPost("/", async (HttpRequest request, HttpContext ctx, ThemeService themes, ILoggerFactory lf, CancellationToken ct) =>
        {
            if (!themes.AllowUploads) throw ApiException.Forbidden("主题上传未启用，请先配置独立管理域名");
            var maxBytes = Math.Max(1024L, themes.MaxUploadBytes);
            if (request.ContentLength is { } cl && cl > maxBytes + 64 * 1024)
                throw ApiException.BadRequest($"主题包不能超过 {Math.Max(1, maxBytes / 1024 / 1024)} MB");

            Stream? stream = null;
            var ownsStream = false;
            try
            {
                if (request.HasFormContentType)
                {
                    var form = await request.ReadFormAsync(ct);
                    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault() ?? throw ApiException.BadRequest("请上传主题 zip 包(字段名 file)");
                    if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) throw ApiException.BadRequest("只接受 .zip 主题包");
                    if (file.Length > maxBytes) throw ApiException.BadRequest($"主题包不能超过 {Math.Max(1, maxBytes / 1024 / 1024)} MB");
                    stream = file.OpenReadStream();
                    ownsStream = true;
                }
                else if (request.ContentType?.Contains("zip", StringComparison.OrdinalIgnoreCase) == true || request.ContentType?.Contains("octet-stream", StringComparison.OrdinalIgnoreCase) == true)
                {
                    stream = request.Body;
                }
                if (stream is null) throw ApiException.BadRequest("请以 multipart/form-data(file 字段)或 application/zip 上传主题包");

                // Stream to a bounded temp file instead of an unbounded MemoryStream so ZipArchive can seek safely.
                var stagingRoot = Path.Combine(themes.UserDir, ".staging");
                Directory.CreateDirectory(stagingRoot);
                var uploadFile = Path.Combine(stagingRoot, "upload-" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    await using (var tmp = new FileStream(uploadFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
                    {
                        var buf = new byte[81920];
                        long written = 0;
                        int read;
                        while ((read = await stream.ReadAsync(buf, ct)) > 0)
                        {
                            written += read;
                            if (written > maxBytes)
                                throw ApiException.BadRequest($"主题包不能超过 {Math.Max(1, maxBytes / 1024 / 1024)} MB");
                            await tmp.WriteAsync(buf.AsMemory(0, read), ct);
                        }
                        tmp.Position = 0;
                        var theme = await themes.InstallAsync(tmp, ct);
                        NodesEndpoints.Audit(lf, ctx, $"install theme {theme.Id} v{theme.Version}", warn: true);
                        return Results.Created($"{themes.ThemeOrigin}/themes/{theme.Id}/", ApiResponse.Ok(theme.ToDto(themes.ActiveId == theme.Id, themes.ThemeOrigin)));
                    }
                }
                finally
                {
                    try { if (File.Exists(uploadFile)) File.Delete(uploadFile); } catch { /* best effort */ }
                }
            }
            finally
            {
                if (ownsStream && stream is not null) await stream.DisposeAsync();
            }
        }).DisableAntiforgery();

        g.MapGet("/{id}/history", async (string id, ThemeService themes, CancellationToken ct) =>
            Results.Ok(ApiResponse.Ok(await themes.HistoryAsync(id, ct))));
        g.MapPost("/{id}/history/{revision}/restore", async (string id, string revision, ThemeService themes, HttpContext ctx, ILoggerFactory lf, CancellationToken ct) =>
        {
            var t = await themes.RestoreRevisionAsync(id, revision, ct);
            NodesEndpoints.Audit(lf, ctx, $"restore theme {id} {revision}", warn: true);
            return Results.Ok(ApiResponse.Ok(t.ToDto(themes.ActiveId == id, themes.ThemeOrigin)));
        });

        g.MapDelete("/{id}", async (string id, HttpContext ctx, ThemeService themes, ILoggerFactory lf, CancellationToken ct) =>
        {
            await themes.DeleteAsync(id, ct);
            NodesEndpoints.Audit(lf, ctx, $"delete theme {id}", warn: true);
            return Results.Ok(ApiResponse.Ok(new { active = themes.ActiveId }));
        });

        g.MapPost("/reload", (ThemeService themes) =>
        {
            themes.Reload();
            return Results.Ok(ApiResponse.Ok(new { active = themes.ActiveId, count = themes.All.Count }));
        });
    }
}
