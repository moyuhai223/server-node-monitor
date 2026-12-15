using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Hubs;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Background;

/// <summary>Every 2 s: offline detection (R9) and batched live pushes to the public/admin hubs; metadata pushes on NodesChanged.</summary>
public sealed class RealtimeBroadcaster : SnmBackgroundService
{
    private readonly IHubContext<PublicHub> _publicHub;
    private readonly AdminLiveClients _adminHub;
    private readonly LiveSnapshotBuilder _builder;
    private readonly SettingsService _settings;
    private readonly ProbeService _probes;
    private readonly ConcurrentQueue<int[]> _metaChanges = new();
    private int _siteChanged;

    public RealtimeBroadcaster(IHubContext<PublicHub> publicHub, AdminLiveClients adminHub, LiveSnapshotBuilder builder,
        SettingsService settings, NodeRegistry registry, ProbeService probes, ILogger<RealtimeBroadcaster> logger) : base(logger, registry)
    {
        _publicHub = publicHub;
        _adminHub = adminHub;
        _builder = builder;
        _settings = settings;
        _probes = probes;
        registry.NodesChanged += ids => _metaChanges.Enqueue(ids);
        settings.Changed += keys =>
        {
            if (keys.Any(k => k.StartsWith("site.public", StringComparison.Ordinal) || k.StartsWith("public.", StringComparison.Ordinal) || k == "alert.offlineTimeoutSec"))
                _metaChanges.Enqueue([]);
            if (keys.Any(k => k is "site.theme" or "site.themeOptions" or "site.publicTitle" or "site.publicSubtitle" || k.StartsWith("public.", StringComparison.Ordinal)))
                Interlocked.Exchange(ref _siteChanged, 1);
        };
    }

    protected override TimeSpan Period => TimeSpan.FromSeconds(2);

    protected override async Task TickAsync(DateTime now, CancellationToken ct)
    {
        var snap = _settings.Snapshot;
        var dirtyNodes = new List<NodeRuntime>();
        var adminItems = new List<AdminNodeLiveDto>();
        var pendingProbes = new List<(NodeRuntime Node, PublicProbeBatchDto Report)>();

        foreach (var node in Registry.All)
        {
            if (_probes.Pending(node) is { } report)
            {
                if (snap.ShowProbes && _builder.IsPublicVisible(node)) pendingProbes.Add((node, report));
                else _probes.Complete(node, report);
            }
            var meta = node.Meta;
            var timeout = meta.OfflineAlertSec ?? snap.OfflineTimeoutSec;
            DateTime? markedOfflineSeen = null;
            lock (node.Sync)
            {
                if (node.Status == NodeStatus.Online && node.LastSeenAt is { } seen && (now - seen).TotalSeconds > timeout)
                {
                    node.Status = NodeStatus.Offline;
                    node.StatusChangedAt = now;
                    node.StateDirty = true;
                    node.Dirty = true;
                    // Rates are meaningless once the node stopped reporting.
                    if (node.Live is { } live) node.Live = live with { RxBps = 0, TxBps = 0 };
                    markedOfflineSeen = seen;
                }
            }
            if (markedOfflineSeen is { } offlineSeen)
                Logger.LogWarning("Node {NodeId} ({Name}) is offline (last seen {Seen:u})", node.Id, meta.PublicName, offlineSeen);

            if (!node.Dirty) continue;
            node.Dirty = false;
            adminItems.Add(_builder.AdminLive(node));
            dirtyNodes.Add(node);
        }

        if (pendingProbes.Count > 0)
        {
            foreach (var chunk in pendingProbes.Chunk(32))
            {
                await Task.WhenAll(chunk.Select(async item =>
                {
                    await _publicHub.Clients.All.SendAsync("probeDelta", item.Report, ct);
                    _probes.Complete(item.Node, item.Report);
                }));
            }
        }

        var ts = LiveSnapshotBuilder.UnixMs(now);
        if (dirtyNodes.Count > 0)
        {
            var batch = _builder.PublicBatch(dirtyNodes, now);
            if (batch.Items.Length > 0) await _publicHub.Clients.All.SendAsync(PublicHubMethods.Batch, batch, ct);
        }
        if (adminItems.Count > 0)
            await _adminHub.Current.SendAsync(AdminHubMethods.Batch, new AdminBatchDto { ServerTs = ts, Items = adminItems.ToArray() }, ct);

        if (Interlocked.Exchange(ref _siteChanged, 0) != 0)
        {
            // Site-level changes (title, theme, theme options) are delivered as a full snapshot so themes can re-render or reload.
            await _publicHub.Clients.All.SendAsync(PublicHubMethods.Snapshot, _builder.PublicSnapshot(now), ct);
        }

        if (!_metaChanges.IsEmpty)
        {
            var ids = new HashSet<int>();
            var all = false;
            while (_metaChanges.TryDequeue(out var batch))
            {
                if (batch.Length == 0) all = true;
                foreach (var id in batch) ids.Add(id);
            }
            // Only attach 60-point probe arrays for nodes that actually changed (or all on global/probe config changes).
            await _publicHub.Clients.All.SendAsync(PublicHubMethods.NodesChanged, _builder.PublicMetadata(all ? null : ids, includeAllProbes: all), ct);
            await _adminHub.Current.SendAsync(AdminHubMethods.NodesChanged, all ? Array.Empty<int>() : ids.ToArray(), ct);
        }
    }
}
