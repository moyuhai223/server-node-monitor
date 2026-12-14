using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SNM.Contracts;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Services;

namespace SNM.Master.Runtime;

/// <summary>Singleton in-memory registry of all nodes (docs/DESIGN.md 3.1). Loaded once at startup; the database is a snapshot.</summary>
public sealed class NodeRegistry(IDbContextFactory<SnmDbContext> dbFactory, SettingsService settings, ILogger<NodeRegistry> logger)
{
    private readonly ConcurrentDictionary<int, NodeRuntime> _nodes = new();
    private readonly ConcurrentDictionary<string, int> _keyIndex = new(StringComparer.Ordinal);
    private readonly Lock _mutationGate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once LoadAsync has finished; background services await it.</summary>
    public Task Ready => _ready.Task;

    /// <summary>Raised when node metadata changed (create/update/delete/reorder/register). Empty array = everything.</summary>
    public event Action<int[]>? NodesChanged;

    public IEnumerable<NodeRuntime> All => _nodes.Values;
    public int Count => _nodes.Count;

    public NodeRuntime? Get(int id) => _nodes.GetValueOrDefault(id);

    public bool TryGetByKey(string agentKey, out NodeRuntime node)
    {
        node = null!;
        if (!_keyIndex.TryGetValue(agentKey, out var id)) return false;
        return _nodes.TryGetValue(id, out node!);
    }

    public async Task LoadAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var nodes = await db.Nodes.AsNoTracking().ToListAsync(ct);
        var states = await db.TrafficStates.AsNoTracking().ToDictionaryAsync(x => x.NodeId, ct);
        var now = DateTime.UtcNow;
        var snap = settings.Snapshot;

        var calendar = nodes.ToDictionary(n => n.Id, n =>
        {
            var today = BillingPeriod.LocalToday(now, BillingPeriod.ResolveTimeZone(n.TimeZoneId, snap.TimeZoneId));
            return (Today: today, Start: BillingPeriod.PeriodStart(today, n.TrafficResetDay));
        });
        var days = calendar.Values.Select(x => x.Today).Distinct().ToArray();
        var periods = calendar.Values.Select(x => x.Start).Distinct().ToArray();
        var monthlyRows = await db.TrafficMonthly.AsNoTracking().Where(x => periods.Contains(x.PeriodStart))
            .ToDictionaryAsync(x => (x.NodeId, x.PeriodStart), ct);
        var dailyRows = await db.TrafficDaily.AsNoTracking().Where(x => days.Contains(x.Date))
            .ToDictionaryAsync(x => (x.NodeId, x.Date), ct);
        foreach (var n in nodes)
        {
            var rt = new NodeRuntime(n);
            var (today, periodStart) = calendar[n.Id];
            var monthly = monthlyRows.GetValueOrDefault((n.Id, periodStart));
            var daily = dailyRows.GetValueOrDefault((n.Id, today));
            TrafficEngine.LoadFrom(rt.Traffic, states.GetValueOrDefault(n.Id), monthly, daily, today, n.TrafficResetDay);
            // A node that was Online when the master stopped is Unknown until it reports again.
            if (rt.Status == NodeStatus.Online) { rt.Status = NodeStatus.Unknown; rt.StateDirty = true; }
            _nodes[n.Id] = rt;
            _keyIndex[n.AgentKey] = n.Id;
        }

        logger.LogInformation("Loaded {Count} nodes into the registry", _nodes.Count);
        _ready.TrySetResult();
    }

    /// <summary>Adds a newly created node or replaces an existing entry (startup / creation / tests).</summary>
    public NodeRuntime Upsert(Node entity)
    {
        lock (_mutationGate)
        {
            if (_nodes.TryGetValue(entity.Id, out var existing))
            {
                ReplaceMetaLocked(existing, entity);
                return existing;
            }
            var created = new NodeRuntime(entity);
            _nodes[entity.Id] = created;
            _keyIndex[entity.AgentKey] = entity.Id;
            return created;
        }
    }

    /// <summary>Updates an existing node's metadata without ever resurrecting a removed node.</summary>
    public bool TryUpdate(Node entity)
    {
        lock (_mutationGate)
        {
            if (!_nodes.TryGetValue(entity.Id, out var existing)) return false;
            ReplaceMetaLocked(existing, entity);
            return true;
        }
    }

    private void ReplaceMetaLocked(NodeRuntime existing, Node entity)
    {
        var oldKey = existing.Meta.AgentKey;
        if (oldKey != entity.AgentKey) _keyIndex.TryRemove(oldKey, out _);
        existing.Meta = entity;
        existing.Disks = NodeRuntime.ParseDisks(entity.DisksJson);
        _keyIndex[entity.AgentKey] = entity.Id;
    }

    public NodeRuntime? Remove(int id)
    {
        lock (_mutationGate)
        {
            if (!_nodes.TryRemove(id, out var rt)) return null;
            _keyIndex.TryRemove(rt.Meta.AgentKey, out _);
            return rt;
        }
    }

    /// <summary>Reloads the traffic runtime from the database (after reset-day / time zone changes made through REST).</summary>
    public async Task ReloadTrafficAsync(NodeRuntime rt, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = rt.Meta;
        var tz = BillingPeriod.ResolveTimeZone(n.TimeZoneId, settings.Snapshot.TimeZoneId);
        var today = BillingPeriod.LocalToday(DateTime.UtcNow, tz);
        var periodStart = BillingPeriod.PeriodStart(today, n.TrafficResetDay);
        var state = await db.TrafficStates.AsNoTracking().FirstOrDefaultAsync(x => x.NodeId == n.Id, ct);
        var monthly = await db.TrafficMonthly.AsNoTracking().FirstOrDefaultAsync(x => x.NodeId == n.Id && x.PeriodStart == periodStart, ct);
        var daily = await db.TrafficDaily.AsNoTracking().FirstOrDefaultAsync(x => x.NodeId == n.Id && x.Date == today, ct);
        lock (rt.Sync)
        {
            var prevRx = rt.Traffic.PrevRx; var prevTx = rt.Traffic.PrevTx; var prevAt = rt.Traffic.PrevAt;
            var boot = rt.Traffic.BootTimeAtPrev; var conn = rt.Traffic.PrevConnectionId;
            TrafficEngine.LoadFrom(rt.Traffic, state, monthly, daily, today, n.TrafficResetDay);
            // keep the live (possibly newer than DB) counter baseline
            if (prevRx >= 0) { rt.Traffic.PrevRx = prevRx; rt.Traffic.PrevTx = prevTx; rt.Traffic.PrevAt = prevAt; rt.Traffic.BootTimeAtPrev = boot; rt.Traffic.PrevConnectionId = conn; }
            rt.Traffic.Dirty = true;
            rt.Traffic.PeriodChanged = true;
        }
    }

    public void RaiseNodesChanged(params int[] ids)
    {
        try { NodesChanged?.Invoke(ids); }
        catch (Exception ex) { logger.LogWarning(ex, "NodesChanged handler failed"); }
    }
}
