using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Auth;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Hubs;

/// <summary>/hubs/agent - MessagePack, AgentKey auth. Performance + fixed network probes; no remote commands.</summary>
[Authorize(AuthenticationSchemes = AgentKeyAuthenticationHandler.SchemeName, Roles = "agent")]
public sealed class AgentHub(NodeRegistry registry, NodeIngestService ingest, AgentConnectionTracker tracker, ProbeService probes, ILogger<AgentHub> logger) : Hub
{
    private const string NodeIdKey = "nodeId";
    private const string RemoteIpKey = "remoteIp";
    private const string DropWarnedKey = "dropWarned";

    private NodeRuntime? CurrentNode()
    {
        if (Context.Items.TryGetValue(NodeIdKey, out var cached) && cached is int id) return registry.Get(id);
        var claim = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(claim, out id)) return null;
        Context.Items[NodeIdKey] = id;
        return registry.Get(id);
    }

    private bool IsAuthorizedForNode(NodeRuntime node)
    {
        var meta = node.Meta;
        if (!meta.Enabled) return false;
        var claimHash = Context.User?.FindFirstValue(AgentKeyAuthenticationHandler.KeyHashClaim);
        return !string.IsNullOrEmpty(claimHash) && string.Equals(claimHash, Tokens.Sha256Base64(meta.AgentKey), StringComparison.Ordinal);
    }

    public override Task OnConnectedAsync()
    {
        var node = CurrentNode();
        var ip = Context.GetHttpContext()?.Connection.RemoteIpAddress;
        Context.Items[RemoteIpKey] = ip;
        if (node is null || !IsAuthorizedForNode(node))
        {
            Context.Abort();
            return Task.CompletedTask;
        }
        tracker.Add(node.Id, Context);
        // Re-check after enrolling in case disable/rotate raced with OnConnectedAsync.
        if (!IsAuthorizedForNode(node))
        {
            tracker.Abort(Context.ConnectionId);
            return Task.CompletedTask;
        }
        logger.LogInformation("Agent connection {ConnectionId} for node {NodeId} from {Ip}", Context.ConnectionId, node.Id, ip);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        tracker.Remove(Context.ConnectionId);
        var node = CurrentNode();
        if (node is not null) ingest.OnDisconnected(node, Context.ConnectionId, exception);
        return Task.CompletedTask;
    }

    [HubMethodName(AgentHubMethods.Register)]
    public async Task<AgentConfigDto> Register(RegisterDto dto)
    {
        var now = DateTime.UtcNow;
        var node = CurrentNode();
        if (node is null || !IsAuthorizedForNode(node))
        {
            Context.Abort();
            throw new HubException("node authorization revoked");
        }
        var ip = Context.Items.TryGetValue(RemoteIpKey, out var o) ? o as IPAddress : null;
        return await ingest.RegisterAsync(node, dto, Context, ip, now, Context.ConnectionAborted);
    }

    [HubMethodName(AgentHubMethods.Heartbeat)]
    public Task Heartbeat(HeartbeatDto dto)
    {
        var now = DateTime.UtcNow;
        var node = CurrentNode();
        if (node is null || !IsAuthorizedForNode(node)) { Context.Abort(); return Task.CompletedTask; }
        var drop = ingest.OnHeartbeat(node, dto, Context.ConnectionId, now);
        HandleDrop(node, drop);
        return Task.CompletedTask;
    }

    [HubMethodName(AgentHubMethods.ReportStatus)]
    public async Task ReportStatus(StatusReportDto dto)
    {
        var now = DateTime.UtcNow;
        var node = CurrentNode();
        if (node is null || !IsAuthorizedForNode(node)) { Context.Abort(); return; }
        var drop = await ingest.StatusAsync(node, dto, Context.ConnectionId, now, Context.ConnectionAborted);
        HandleDrop(node, drop);
    }

    private void HandleDrop(NodeRuntime node, DropReason drop)
    {
        switch (drop)
        {
            case DropReason.None:
                return;
            case DropReason.StaleConnection:
                logger.LogWarning("Node {NodeId}: message on stale connection {ConnectionId}; aborting", node.Id, Context.ConnectionId);
                Context.Abort();
                return;
            case DropReason.Unregistered:
                if (!Context.Items.ContainsKey(DropWarnedKey))
                {
                    Context.Items[DropWarnedKey] = true;
                    logger.LogWarning("Node {NodeId}: message before register on {ConnectionId}; dropped", node.Id, Context.ConnectionId);
                }
                return;
            case DropReason.Sequence:
                logger.LogDebug("Node {NodeId}: duplicate/out-of-order heartbeat dropped", node.Id);
                return;
        }
    }

    [HubMethodName(AgentHubMethods.GetProbes)]
    public ProbeConfigDto GetProbes()
    {
        var node = CurrentNode();
        if (node is null || !IsAuthorizedForNode(node)) { Context.Abort(); throw new HubException("node authorization revoked"); }
        lock (node.Sync)
        {
            if (!node.Registered || node.ConnectionId != Context.ConnectionId) throw new HubException("register first");
            return probes.Configuration(node);
        }
    }

    [HubMethodName(AgentHubMethods.ProbeResult)]
    public Task ProbeResult(ProbeResultDto result)
    {
        var node = CurrentNode();
        if (node is null || !IsAuthorizedForNode(node)) { Context.Abort(); return Task.CompletedTask; }
        probes.Accept(node, Context.ConnectionId, result, DateTime.UtcNow);
        return Task.CompletedTask;
    }
}

/// <summary>/hubs/public - anonymous, sanitized data only (PRD 6.2).</summary>
public sealed class PublicHub(LiveSnapshotBuilder builder, SNM.Master.Api.Endpoints.HubStats stats) : Hub
{
    public override async Task OnConnectedAsync()
    {
        stats.PublicConnected();
        await Clients.Caller.SendAsync(PublicHubMethods.Snapshot, builder.PublicSnapshot(DateTime.UtcNow), Context.ConnectionAborted);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        stats.PublicDisconnected();
        return Task.CompletedTask;
    }

    public PublicProbeDto? GetProbeWindow(int nodeId, int targetId) => builder.PublicProbeWindow(nodeId, targetId);

    [HubMethodName(PublicHubMethods.GetSnapshot)]
    public PublicSnapshotDto GetSnapshot() => builder.PublicSnapshot(DateTime.UtcNow);
}

/// <summary>/hubs/admin - JWT protected, full live data.</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin")]
public sealed class AdminHub(LiveSnapshotBuilder builder) : Hub
{
    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.SendAsync(AdminHubMethods.Snapshot, builder.AdminSnapshot(DateTime.UtcNow), Context.ConnectionAborted);
    }

    [HubMethodName(AdminHubMethods.GetSnapshot)]
    public AdminSnapshotDto GetSnapshot() => builder.AdminSnapshot(DateTime.UtcNow);

    [HubMethodName(AdminHubMethods.GetHistory)]
    public AdminHistoryDto? GetHistory(int nodeId) => builder.AdminHistory(nodeId);
}
