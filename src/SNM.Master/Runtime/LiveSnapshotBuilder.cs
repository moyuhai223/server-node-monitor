using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Master.Services;

namespace SNM.Master.Runtime;

/// <summary>Builds the browser-facing DTOs from NodeRuntime (docs/PROTOCOL.md 5-6). The public builder is a strict whitelist.</summary>
public sealed class LiveSnapshotBuilder(NodeRegistry registry, SettingsService settings, ProbeService probes)
{
    public static long UnixMs(DateTime utc) => new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();

    public static ushort Permille(double used, double total) => total <= 0 ? (ushort)0 : (ushort)Math.Clamp(Math.Round(used * 1000 / total), 0, 1000);

    public bool IsPublicVisible(NodeRuntime n) => n.Meta.Enabled && n.Meta.PublicVisible;

    public IEnumerable<NodeRuntime> PublicNodes() => registry.All.Where(IsPublicVisible).OrderBy(n => n.Meta.SortOrder).ThenBy(n => n.Meta.Id);

    public PublicSiteDto Site() => Site(settings.Snapshot);

    private static PublicSiteDto Site(SettingsSnapshot s)
    {
        return new PublicSiteDto
        {
            Version = AppInfo.ShortVersion,
            Title = s.PublicTitle, Subtitle = s.PublicSubtitle, ShowOs = s.ShowOs, ShowCountry = s.ShowCountry, ShowProbes = s.ShowProbes,
            ShowSpecs = s.ShowSpecs, ShowTraffic = s.ShowTraffic, OfflineTimeoutSec = s.OfflineTimeoutSec,
            Theme = s.Theme, ThemeOptions = s.ThemeOptions,
        };
    }

    public PublicNodeLiveDto PublicLive(NodeRuntime n) => PublicLive(n, settings.Snapshot);

    private static PublicNodeLiveDto PublicLive(NodeRuntime n, SettingsSnapshot s)
    {
        var live = n.Live;
        var meta = n.Meta;
        var diskTotal = n.DiskTotalMb();
        long diskUsed = 0;
        if (live is not null) foreach (var d in live.DiskUsedMb) diskUsed += d;
        byte status;
        long perRx, perTx;
        lock (n.Sync)
        {
            status = n.Status;
            perRx = n.Traffic.PerRx;
            perTx = n.Traffic.PerTx;
        }
        return new PublicNodeLiveDto
        {
            Id = n.Id,
            Status = status,
            Cpu = live?.Cpu ?? 0,
            Mem = live is null ? (ushort)0 : Permille(live.MemUsedMb, meta.MemTotalMb),
            Disk = live is null ? (ushort)0 : Permille(diskUsed, diskTotal),
            RxBps = live?.RxBps ?? 0,
            TxBps = live?.TxBps ?? 0,
            UptimeSec = live?.UptimeSec ?? 0,
            TrafficUsedBytes = s.ShowTraffic ? (ulong)Math.Max(BillingPeriod.Billed(perRx, perTx, meta.TrafficCountMode), 0) : 0,
            Ts = live is null ? 0 : UnixMs(live.Ts),
        };
    }

    public PublicHistoryDto PublicHistory(NodeRuntime n)
    {
        var pts = n.History.Snapshot();
        return new PublicHistoryDto
        {
            Cpu = pts.Select(p => p.Cpu).ToArray(),
            Mem = pts.Select(p => p.MemPermille).ToArray(),
            Rx = pts.Select(p => p.RxBps).ToArray(),
            Tx = pts.Select(p => p.TxBps).ToArray(),
        };
    }

    public PublicNodeDto PublicNode(NodeRuntime n, bool withHistory) => PublicNode(n, withHistory, settings.Snapshot, includeProbes: true);

    private PublicNodeDto PublicNode(NodeRuntime n, bool withHistory, SettingsSnapshot s, bool includeProbes)
    {
        var meta = n.Meta;
        var (os, icon) = s.ShowOs ? PublicOsLabel.Describe(meta.Os) : ("", "");
        return new PublicNodeDto
        {
            Id = n.Id,
            Name = meta.PublicName,
            Cc = s.ShowCountry ? n.CountryCode : "",
            OsLabel = os, OsIcon = icon,
            Order = meta.SortOrder,
            Cores = s.ShowSpecs ? (ushort)Math.Clamp(meta.CpuCores, 0, ushort.MaxValue) : (ushort)0,
            MemTotalMb = s.ShowSpecs ? (uint)Math.Clamp(meta.MemTotalMb, 0, uint.MaxValue) : 0,
            DiskTotalMb = s.ShowSpecs ? (ulong)Math.Max(n.DiskTotalMb(), 0) : 0,
            TrafficLimitBytes = s.ShowTraffic ? (ulong)Math.Max(meta.TrafficLimitBytes, 0) : 0,
            Live = PublicLive(n, s),
            Hist = withHistory ? PublicHistory(n) : null,
            Probes = !includeProbes ? null : (s.ShowProbes ? probes.Snapshot(n) : []),
        };
    }

    private PublicNodeDto[] PublicNodeList(bool withHistory, SettingsSnapshot s, IReadOnlySet<int>? probeNodeIds = null, bool includeAllProbes = true) =>
        PublicNodes().Select(n => PublicNode(n, withHistory, s, includeAllProbes || (probeNodeIds?.Contains(n.Id) ?? false))).ToArray();

    public PublicProbeDto? PublicProbeWindow(int nodeId, int targetId) =>
        settings.Snapshot.ShowProbes && registry.Get(nodeId) is { } node ? probes.PublicWindow(node, targetId) : null;

    public PublicNodeDto[] PublicMetadata(IReadOnlySet<int>? changedNodeIds = null, bool includeAllProbes = true) =>
        PublicNodeList(false, settings.Snapshot, changedNodeIds, includeAllProbes);

    public PublicBatchDto PublicBatch(IEnumerable<NodeRuntime> dirty, DateTime now)
    {
        var s = settings.Snapshot;
        return new() { ServerTs = UnixMs(now), Items = dirty.Where(IsPublicVisible).Select(n => PublicLive(n, s)).ToArray() };
    }

    public PublicSnapshotDto PublicSnapshot(DateTime now)
    {
        // Use one settings revision for the site's flags and every nested DTO in this message.
        var s = settings.Snapshot;
        return new() { ServerTs = UnixMs(now), Site = Site(s), Nodes = PublicNodeList(true, s) };
    }

    public AdminNodeLiveDto AdminLive(NodeRuntime n)
    {
        var live = n.Live;
        var meta = n.Meta;
        byte status;
        bool connected;
        DateTime? lastSeen;
        string remoteIp;
        long perRx, perTx;
        uint lastSeq;
        lock (n.Sync)
        {
            status = n.Status;
            connected = n.Connected;
            lastSeen = n.LastSeenAt;
            remoteIp = n.RemoteIp;
            perRx = n.Traffic.PerRx;
            perTx = n.Traffic.PerTx;
            lastSeq = n.LastSeq;
        }
        return new AdminNodeLiveDto
        {
            Id = n.Id,
            Status = status,
            Connected = connected,
            Cpu = live?.Cpu ?? 0,
            MemUsedMb = live?.MemUsedMb ?? 0,
            SwapUsedMb = live?.SwapUsedMb ?? 0,
            DiskUsedMb = live is null ? [] : live.DiskUsedMb.Select(d => (ulong)d).ToArray(),
            RxBps = live?.RxBps ?? 0,
            TxBps = live?.TxBps ?? 0,
            Load1 = live?.Load1 ?? 0,
            UptimeSec = live?.UptimeSec ?? 0,
            LastSeenTs = lastSeen is { } ls ? UnixMs(ls) : 0,
            RemoteIp = remoteIp,
            TrafficUsedBytes = (ulong)Math.Max(BillingPeriod.Billed(perRx, perTx, meta.TrafficCountMode), 0),
            TrafficRxBytes = (ulong)Math.Max(perRx, 0),
            TrafficTxBytes = (ulong)Math.Max(perTx, 0),
            Seq = lastSeq,
        };
    }

    public AdminSnapshotDto AdminSnapshot(DateTime now) => new()
    {
        ServerTs = UnixMs(now),
        Nodes = registry.All.OrderBy(n => n.Meta.SortOrder).ThenBy(n => n.Id).Select(AdminLive).ToArray(),
    };

    public AdminHistoryDto? AdminHistory(int nodeId)
    {
        var n = registry.Get(nodeId);
        if (n is null) return null;
        var pts = n.History.Snapshot();
        return new AdminHistoryDto
        {
            Id = nodeId,
            Ts = pts.Select(p => p.Ts).ToArray(),
            Cpu = pts.Select(p => p.Cpu).ToArray(),
            Mem = pts.Select(p => p.MemPermille).ToArray(),
            Rx = pts.Select(p => p.RxBps).ToArray(),
            Tx = pts.Select(p => p.TxBps).ToArray(),
        };
    }
}
