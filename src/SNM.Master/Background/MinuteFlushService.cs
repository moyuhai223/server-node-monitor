using Microsoft.EntityFrameworkCore;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Background;

/// <summary>Every minute (:05): completed 1-minute buckets, traffic state/daily/monthly rows and node state columns, one transaction.</summary>
public sealed class MinuteFlushService(IDbContextFactory<SnmDbContext> dbFactory, DbWriteLock writeLock,
    NodeRegistry registry, ILogger<MinuteFlushService> logger) : SnmBackgroundService(logger, registry)
{
    public const int MaxFlushQueuePerNode = 120;
    private int _consecutiveFailures;

    protected override TimeSpan Period => TimeSpan.FromSeconds(60);
    protected override TimeSpan InitialDelay(DateTime now) => AlignTo(now, 60, 5);

    protected override Task TickAsync(DateTime now, CancellationToken ct) => FlushAsync(now, includeOpenBuckets: false, ct);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await FlushAsync(DateTime.UtcNow, includeOpenBuckets: true, CancellationToken.None);
            Logger.LogInformation("Final flush completed");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Final flush failed");
        }
    }

    public async Task FlushAsync(DateTime now, bool includeOpenBuckets, CancellationToken ct)
    {
        // Serialize collection as well as persistence: a waiting/cancelled flush must not detach work.
        using var writeLease = await writeLock.AcquireAsync(ct);
        var currentBucket = UnixSeconds(now) / 60 * 60;
        var rows = new List<Metric1m>();
        var probeHours = new List<ProbeHour>();
        var firstHour = ProbeHour.FirstHour(UnixSeconds(now), 30);
        var work = new List<NodeRuntime>();
        var acknowledgements = new List<(NodeRuntime Node, ClosedPeriod[] Closed, (DateOnly, long, long)[] Days)>();

        foreach (var node in Registry.All)
        {
            while (node.FlushQueue.TryDequeue(out var row)) rows.Add(row);
            lock (node.Sync)
            {
                foreach (var h in node.PendingProbeHours.Values)
                    if (h.Hour >= firstHour) probeHours.Add(h);
                node.PendingProbeHours.Clear();
                if (node.Acc is { Samples: > 0 } acc && (includeOpenBuckets || acc.BucketTs < currentBucket))
                {
                    rows.Add(acc.ToRow(node.Id));
                    node.Acc = null; // the queued row owns these samples; new heartbeats open a new bucket
                }
                if (node.Traffic.Dirty || node.StateDirty) work.Add(node);
            }
        }

        if (rows.Count == 0 && work.Count == 0 && probeHours.Count == 0) return;

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var touchedIds = work.Select(x => x.Id)
                .Concat(rows.Select(x => x.NodeId))
                .Concat(probeHours.Select(x => x.NodeId))
                .Distinct()
                .ToArray();
            var aliveIds = new HashSet<int>();
            foreach (var chunk in touchedIds.Chunk(500))
            {
                foreach (var id in await db.Nodes.AsNoTracking().Where(x => chunk.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct))
                    aliveIds.Add(id);
            }
            if (aliveIds.Count < touchedIds.Length)
            {
                probeHours = probeHours.Where(x => aliveIds.Contains(x.NodeId)).ToList();
                rows = rows.Where(x => aliveIds.Contains(x.NodeId)).ToList();
                work = work.Where(x => aliveIds.Contains(x.Id)).ToList();
                if (rows.Count == 0 && work.Count == 0 && probeHours.Count == 0) return;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);

            foreach (var chunk in probeHours.Chunk(64)) await UpsertProbeHoursAsync(db, chunk, ct);
            foreach (var chunk in rows.Chunk(48)) await UpsertMetricsAsync(db, chunk, ct);

            // Read only current/pending dates, in bounded ID batches. Keep a key set so a rollover
            // arriving during the write can use the original lookup path rather than assume absence.
            var dailyKeys = new HashSet<(int, DateOnly)>();
            var monthlyKeys = new HashSet<(int, DateOnly)>();
            foreach (var node in work)
                lock (node.Sync)
                {
                    dailyKeys.Add((node.Id, node.Traffic.Day));
                    foreach (var d in node.Traffic.PendingDays) dailyKeys.Add((node.Id, d.Item1));
                    monthlyKeys.Add((node.Id, node.Traffic.PeriodStart));
                    foreach (var p in node.Traffic.PendingClosed) monthlyKeys.Add((node.Id, p.PeriodStart));
                }
            var days = dailyKeys.Select(x => x.Item2).Distinct().ToArray();
            var periods = monthlyKeys.Select(x => x.Item2).Distinct().ToArray();
            var states = new Dictionary<int, TrafficState>();
            var dailyRows = new Dictionary<(int, DateOnly), TrafficDaily>();
            var monthlyRows = new Dictionary<(int, DateOnly), TrafficMonthly>();
            foreach (var ids in work.Select(x => x.Id).Chunk(500))
            {
                foreach (var row in await db.TrafficStates.Where(x => ids.Contains(x.NodeId)).ToListAsync(ct)) states[row.NodeId] = row;
                foreach (var row in await db.TrafficDaily.Where(x => ids.Contains(x.NodeId) && days.Contains(x.Date)).ToListAsync(ct)) dailyRows[(row.NodeId, row.Date)] = row;
                foreach (var row in await db.TrafficMonthly.Where(x => ids.Contains(x.NodeId) && periods.Contains(x.PeriodStart)).ToListAsync(ct)) monthlyRows[(row.NodeId, row.PeriodStart)] = row;
            }

            foreach (var node in work)
            {
                TrafficRuntime t;
                long prevRx, prevTx; DateTime prevAt; DateTime? bootPrev; string? prevConn;
                DateOnly day, pStart, pEnd; long dayRx, dayTx, perRx, perTx;
                ClosedPeriod[] closed; (DateOnly, long, long)[] pastDays;
                bool trafficDirty, stateDirty;
                DateTime? lastSeen, statusChanged; int status; string remoteIp;

                lock (node.Sync)
                {
                    t = node.Traffic;
                    trafficDirty = t.Dirty; stateDirty = node.StateDirty;
                    prevRx = t.PrevRx; prevTx = t.PrevTx; prevAt = t.PrevAt; bootPrev = t.BootTimeAtPrev; prevConn = t.PrevConnectionId;
                    day = t.Day; dayRx = t.DayRx; dayTx = t.DayTx; pStart = t.PeriodStart; pEnd = t.PeriodEnd; perRx = t.PerRx; perTx = t.PerTx;
                    closed = t.PendingClosed.ToArray(); pastDays = t.PendingDays.ToArray();
                    // Keep rollovers until commit; heartbeats may append more while the database is writing.
                    if (trafficDirty) acknowledgements.Add((node, closed, pastDays));
                    t.Dirty = false; node.StateDirty = false;
                    lastSeen = node.LastSeenAt; statusChanged = node.StatusChangedAt; status = node.Status; remoteIp = node.RemoteIp;
                }

                var meta = node.Meta;
                if (trafficDirty)
                {
                    var state = states.GetValueOrDefault(node.Id);
                    if (state is null) { state = new TrafficState { NodeId = node.Id }; db.TrafficStates.Add(state); }
                    state.PrevRx = prevRx; state.PrevTx = prevTx; state.PrevAtUtc = prevAt == DateTime.MinValue ? null : prevAt;
                    state.BootTimeAtPrevUtc = bootPrev; state.PrevConnectionId = prevConn; state.UpdatedAt = now;

                    foreach (var (date, rx, txb) in pastDays) await UpsertDailyAsync(db, node.Id, date, rx, txb, now, dailyRows, dailyKeys, ct);
                    if (day != default) await UpsertDailyAsync(db, node.Id, day, dayRx, dayTx, now, dailyRows, dailyKeys, ct);

                    foreach (var c in closed)
                        await UpsertMonthlyAsync(db, node.Id, c.PeriodStart, c.PeriodEnd, c.Rx, c.Tx, meta, closedFlag: true, now, monthlyRows, monthlyKeys, ct);
                    if (pStart != default)
                        await UpsertMonthlyAsync(db, node.Id, pStart, pEnd, perRx, perTx, meta, closedFlag: false, now, monthlyRows, monthlyKeys, ct);
                }

                if (stateDirty)
                {
                    await db.Nodes.Where(x => x.Id == node.Id).ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.LastSeenAt, lastSeen)
                        .SetProperty(x => x.Status, status)
                        .SetProperty(x => x.StatusChangedAt, statusChanged)
                        .SetProperty(x => x.LastRemoteIp, remoteIp.Length > 0 ? remoteIp : null), ct);
                }
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            foreach (var (node, closed, pastDays) in acknowledgements)
            {
                lock (node.Sync)
                {
                    // Acknowledge only this transaction's entries, never concurrent rollovers/dirty flags.
                    foreach (var entry in closed) node.Traffic.PendingClosed.Remove(entry);
                    foreach (var entry in pastDays) node.Traffic.PendingDays.Remove(entry);
                }
            }
            _consecutiveFailures = 0;
            Logger.LogDebug("Flushed {Rows} metric rows and {Nodes} node states", rows.Count, work.Count);
        }
        catch (Exception ex)
        {
            foreach (var h in probeHours)
            {
                if (Registry.Get(h.NodeId) is not { } node) continue;
                lock (node.Sync)
                {
                    var key = (h.Hour, h.Revision);
                    if (node.PendingProbeHours.TryGetValue(key, out var newer)) newer.MergeCounts(h);
                    else node.PendingProbeHours[key] = h;
                }
            }
            // Put the metric rows back with a per-node bound so persistent DB errors cannot leak memory indefinitely.
            foreach (var row in rows)
            {
                if (Registry.Get(row.NodeId) is not { } node) continue;
                node.FlushQueue.Enqueue(row);
                while (node.FlushQueue.Count > MaxFlushQueuePerNode) node.FlushQueue.TryDequeue(out _);
            }
            foreach (var node in work)
            {
                if (Registry.Get(node.Id) is null) continue;
                lock (node.Sync) { node.Traffic.Dirty = true; node.StateDirty = true; }
            }
            if (ex is OperationCanceledException) throw;
            _consecutiveFailures++;
            if (_consecutiveFailures >= 3) Logger.LogError(ex, "Minute flush failed {Count} times in a row", _consecutiveFailures);
            else Logger.LogWarning(ex, "Minute flush failed; will retry");
        }
    }

    private static Task UpsertProbeHoursAsync(SnmDbContext db, ProbeHour[] rows, CancellationToken ct)
    {
        // Only parameter positions are generated here. Names and all other values are bound parameters.
        var args = new List<object>(rows.Length * 11);
        var values = new List<string>(rows.Length);
        foreach (var h in rows)
        {
            values.Add("(" + string.Join(",", Enumerable.Range(args.Count, 11).Select(i => "{" + i + "}")) + ")");
            args.AddRange([h.NodeId, h.Hour, h.TargetId, h.Revision, h.Name, h.Kind, h.Success, h.Timeout, h.Error, h.Unsupported, h.TotalUs]);
        }
        var sql = "INSERT INTO ProbeHours (NodeId,Hour,TargetId,Revision,Name,Kind,Success,Timeout,Error,Unsupported,TotalUs) VALUES "
            + string.Join(",", values) + """
             ON CONFLICT(NodeId,Hour,TargetId,Revision) DO UPDATE SET Name=excluded.Name,
             Success=Success+excluded.Success, Timeout=Timeout+excluded.Timeout, Error=Error+excluded.Error,
             Unsupported=Unsupported+excluded.Unsupported, TotalUs=TotalUs+excluded.TotalUs
            """;
        return db.Database.ExecuteSqlRawAsync(sql, args, ct);
    }

    private static Task UpsertMetricsAsync(SnmDbContext db, Metric1m[] rows, CancellationToken ct)
    {
        var args = new List<object>(rows.Length * 18);
        var values = new List<string>(rows.Length);
        foreach (var r in rows)
        {
            values.Add("(" + string.Join(",", Enumerable.Range(args.Count, 18).Select(i => "{" + i + "}")) + ")");
            args.AddRange([
                r.NodeId, r.Ts, r.Samples, r.CpuAvg, r.CpuMax, r.MemUsedAvgMb, r.MemUsedMaxMb, r.SwapUsedAvgMb,
                r.DiskUsedMb, r.DiskTotalMb, r.RxBpsAvg, r.RxBpsMax, r.TxBpsAvg, r.TxBpsMax, r.RxBytes, r.TxBytes,
                r.Load1Avg, r.Load1Max,
            ]);
        }
        var sql = "INSERT INTO Metrics1m (NodeId,Ts,Samples,CpuAvg,CpuMax,MemUsedAvgMb,MemUsedMaxMb,SwapUsedAvgMb,DiskUsedMb,DiskTotalMb,RxBpsAvg,RxBpsMax,TxBpsAvg,TxBpsMax,RxBytes,TxBytes,Load1Avg,Load1Max) VALUES "
            + string.Join(",", values) + """
             ON CONFLICT(NodeId, Ts) DO UPDATE SET
              Samples = Samples + excluded.Samples,
              CpuAvg = (CpuAvg * Samples + excluded.CpuAvg * excluded.Samples) / (Samples + excluded.Samples),
              CpuMax = MAX(CpuMax, excluded.CpuMax),
              MemUsedAvgMb = (MemUsedAvgMb * Samples + excluded.MemUsedAvgMb * excluded.Samples) / (Samples + excluded.Samples),
              MemUsedMaxMb = MAX(MemUsedMaxMb, excluded.MemUsedMaxMb),
              SwapUsedAvgMb = (SwapUsedAvgMb * Samples + excluded.SwapUsedAvgMb * excluded.Samples) / (Samples + excluded.Samples),
              DiskUsedMb = excluded.DiskUsedMb, DiskTotalMb = excluded.DiskTotalMb,
              RxBpsAvg = (RxBpsAvg * Samples + excluded.RxBpsAvg * excluded.Samples) / (Samples + excluded.Samples),
              RxBpsMax = MAX(RxBpsMax, excluded.RxBpsMax),
              TxBpsAvg = (TxBpsAvg * Samples + excluded.TxBpsAvg * excluded.Samples) / (Samples + excluded.Samples),
              TxBpsMax = MAX(TxBpsMax, excluded.TxBpsMax),
              RxBytes = RxBytes + excluded.RxBytes, TxBytes = TxBytes + excluded.TxBytes,
              Load1Avg = (Load1Avg * Samples + excluded.Load1Avg * excluded.Samples) / (Samples + excluded.Samples),
              Load1Max = MAX(Load1Max, excluded.Load1Max)
            """;
        return db.Database.ExecuteSqlRawAsync(sql, args, ct);
    }

    private static async Task UpsertDailyAsync(SnmDbContext db, int nodeId, DateOnly date, long rx, long tx, DateTime now, Dictionary<(int, DateOnly), TrafficDaily> loaded, HashSet<(int, DateOnly)> prefetched, CancellationToken ct)
    {
        var row = loaded.GetValueOrDefault((nodeId, date));
        if (row is null && !prefetched.Contains((nodeId, date)))
            row = await db.TrafficDaily.FirstOrDefaultAsync(x => x.NodeId == nodeId && x.Date == date, ct);
        if (row is null) { row = new TrafficDaily { NodeId = nodeId, Date = date }; db.TrafficDaily.Add(row); }
        loaded[(nodeId, date)] = row;
        row.RxBytes = rx; row.TxBytes = tx; row.UpdatedAt = now;
    }

    private static async Task UpsertMonthlyAsync(SnmDbContext db, int nodeId, DateOnly start, DateOnly end, long rx, long tx, Node meta, bool closedFlag, DateTime now, Dictionary<(int, DateOnly), TrafficMonthly> loaded, HashSet<(int, DateOnly)> prefetched, CancellationToken ct)
    {
        var row = loaded.GetValueOrDefault((nodeId, start));
        if (row is null && !prefetched.Contains((nodeId, start)))
            row = await db.TrafficMonthly.FirstOrDefaultAsync(x => x.NodeId == nodeId && x.PeriodStart == start, ct);
        if (row is null)
        {
            row = new TrafficMonthly { NodeId = nodeId, PeriodStart = start };
            db.TrafficMonthly.Add(row);
        }
        loaded[(nodeId, start)] = row;
        row.PeriodEnd = end; row.RxBytes = rx; row.TxBytes = tx;
        row.BilledBytes = BillingPeriod.Billed(rx, tx, meta.TrafficCountMode);
        row.LimitBytes = meta.TrafficLimitBytes; row.CountMode = meta.TrafficCountMode; row.ResetDay = meta.TrafficResetDay;
        row.Closed = closedFlag; row.UpdatedAt = now;
    }
}
