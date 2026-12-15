using SNM.Master.Services;
using SNM.Master.Background;

namespace SNM.Master.Api.Endpoints;

public static class BackupEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/system/backups").RequireAuthorization("Admin");
        g.MapGet("/", (DatabaseBackups backups) => Results.Ok(ApiResponse.Ok(backups.List())));
        g.MapPost("/", async (DatabaseBackups backups, HttpContext ctx, ILoggerFactory lf, CancellationToken ct) =>
        {
            var snapshot = await backups.CreateAsync(ct);
            NodesEndpoints.Audit(lf, ctx, $"create database backup {snapshot.Id}", warn: true);
            return Results.Created($"/api/system/backups/{snapshot.Id}", ApiResponse.Ok(snapshot));
        });
        g.MapGet("/schedule/status", async (BackupSchedulerService scheduler, CancellationToken ct) =>
            Results.Ok(ApiResponse.Ok(await scheduler.StatusAsync(ct))));
        g.MapGet("/scheduled", (DatabaseBackups backups) => Results.Ok(ApiResponse.Ok(backups.List(true))));
        g.MapGet("/scheduled/{id}", (string id, DatabaseBackups backups, HttpContext ctx, ILoggerFactory lf) => Download(id, true, backups, ctx, lf));
        g.MapGet("/scheduled/{id}/compatibility", (string id, DatabaseBackups backups) => Results.Ok(ApiResponse.Ok(backups.Compatibility(id, scheduled: true))));
        g.MapGet("/scheduled/{id}/restore-script", (string id, DatabaseBackups backups, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(backups.RestoreScript(id, scheduled: true)), "application/octet-stream", "restore-master.sh");
        });
        g.MapDelete("/scheduled/{id}", async (string id, DatabaseBackups backups, HttpContext ctx, ILoggerFactory lf, CancellationToken ct) =>
        {
            await backups.DeleteAsync(id, scheduled: true, ct);
            NodesEndpoints.Audit(lf, ctx, $"delete scheduled database backup {id}", warn: true);
            return Results.NoContent();
        });
        g.MapGet("/{id}", (string id, DatabaseBackups backups, HttpContext ctx, ILoggerFactory lf) => Download(id, false, backups, ctx, lf));
        static IResult Download(string id, bool scheduled, DatabaseBackups backups, HttpContext ctx, ILoggerFactory lf)
        {
            var stream = backups.Open(id, scheduled);
            ctx.Response.Headers.CacheControl = "no-store";
            NodesEndpoints.Audit(lf, ctx, $"download database backup {id}", warn: true);
            return Results.File(stream, "application/octet-stream", $"snm-{id}.db");
        }
        g.MapGet("/{id}/compatibility", (string id, DatabaseBackups backups) => Results.Ok(ApiResponse.Ok(backups.Compatibility(id))));
        g.MapGet("/{id}/restore-script", (string id, DatabaseBackups backups, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(backups.RestoreScript(id)), "application/octet-stream", "restore-master.sh");
        });
        g.MapDelete("/{id}", async (string id, DatabaseBackups backups, HttpContext ctx, ILoggerFactory lf, CancellationToken ct) =>
        {
            await backups.DeleteAsync(id, ct);
            NodesEndpoints.Audit(lf, ctx, $"delete database backup {id}", warn: true);
            return Results.NoContent();
        });
    }
}
