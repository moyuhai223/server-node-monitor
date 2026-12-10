using Microsoft.EntityFrameworkCore;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Api.Endpoints;

public static class ProbesEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings/probes").RequireAuthorization("Admin");
        group.MapGet("/", (ProbeService probes, NodeRegistry registry) => Results.Ok(ApiResponse.Ok(new
        {
            targets = probes.Targets,
            nodes = registry.All.OrderBy(n => n.Meta.SortOrder).Select(n => new { id = n.Id, name = n.Meta.PublicName, enabled = n.Meta.Enabled, probes = probes.Snapshot(n) }).ToArray(),
        })));
        group.MapGet("/history/{nodeId:int}", async (int nodeId, int? days, int? page, NodeRegistry registry,
            IDbContextFactory<SnmDbContext> factory, CancellationToken ct) =>
        {
            var span = days ?? 1; var number = page ?? 1;
            if (span is < 1 or > 30 || number is < 1 or > 100000) throw ApiException.BadRequest("天数须为 1–30，页码无效或超出上限");
            if (registry.Get(nodeId) is null) throw ApiException.NodeNotFound();
            var unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var first = ProbeHour.FirstHour(unix, span);
            await using var db = await factory.CreateDbContextAsync(ct);
            var rows = await db.ProbeHours.AsNoTracking().Where(h => h.NodeId == nodeId && h.Hour >= first && h.Hour <= unix)
                .OrderByDescending(h => h.Hour).ThenBy(h => h.TargetId).ThenBy(h => h.Revision)
                .Skip((number - 1) * 50).Take(51).ToListAsync(ct);
            return Results.Ok(ApiResponse.Ok(new { page = number, hasMore = rows.Count > 50,
                items = rows.Take(50).Select(h => new { h.TargetId, h.Name, h.Kind, h.Revision, h.Hour, h.Success, h.Timeout, h.Error, h.Unsupported,
                    avgMs = h.Success == 0 ? (double?)null : h.TotalUs / (1000d * h.Success),
                    failurePct = h.Success + h.Timeout + h.Error == 0 ? (double?)null :
                        100d * (h.Timeout + h.Error) / (h.Success + h.Timeout + h.Error) }) }));
        });
        group.MapPut("/", async (ProbeTarget[] targets, ProbeService probes, HttpContext ctx, ILoggerFactory lf, CancellationToken ct) =>
        {
            await probes.SaveAsync(targets, ct);
            NodesEndpoints.Audit(lf, ctx, $"update {targets.Length} probe targets");
            return Results.Ok(ApiResponse.Ok(new { targets = probes.Targets }));
        });
    }
}
