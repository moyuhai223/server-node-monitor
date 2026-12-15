using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SNM.Contracts;
using SNM.Master.Alerting;
using SNM.Master.Api;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;

namespace SNM.Master.Background;

public sealed record BackupRunState(string? CompletedDay = null, DateTime? LastAttemptUtc = null,
    DateTime? LastSuccessUtc = null, DateTime? RetryUtc = null, string? LastError = null, long? OpenEventId = null, string? PendingDay = null);

public sealed class BackupSchedulerService(DatabaseBackups backups, SettingsService settings, IDbContextFactory<SnmDbContext> factory,
    NotificationDispatcher dispatcher, NodeRegistry registry, ILogger<BackupSchedulerService> logger) : SnmBackgroundService(logger, registry)
{
    // Internal state lives outside editable setting definitions. State and notification rows commit together.
    private const string StateKey = "internal.backupRun";
    private readonly SemaphoreSlim _tick = new(1, 1);
    private volatile bool _maybeOpenIncident = true;
    protected override TimeSpan Period => TimeSpan.FromMinutes(1);
    protected override Task TickAsync(DateTime now, CancellationToken ct) => RunDueAsync(now, ct);

    public async Task<BackupRunState> StatusAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var json = await db.Settings.Where(x => x.Key == StateKey).Select(x => x.Value).SingleOrDefaultAsync(ct);
        return json is null ? new() : JsonSerializer.Deserialize<BackupRunState>(json) ?? throw new InvalidDataException("备份状态无效");
    }

    internal async Task RunDueAsync(DateTime now, CancellationToken ct)
    {
        if (!settings.Snapshot.AutoBackupEnabled)
        {
            if (_maybeOpenIncident && await _tick.WaitAsync(0, ct))
            {
                try { await CloseOpenIncidentIfDisabledAsync(now, ct); }
                finally { _tick.Release(); }
            }
            return;
        }
        if (!await _tick.WaitAsync(0, ct)) return;
        try
        {
            var cfg = settings.Snapshot;
            var local = TimeZoneInfo.ConvertTimeFromUtc(now, cfg.TimeZone);
            if (!cfg.AutoBackupEnabled) { await CloseOpenIncidentIfDisabledAsync(now, ct); return; }
            var state = await StatusAsync(ct);
            var day = DateOnly.FromDateTime(local);
            if (local.Hour < cfg.AutoBackupHour)
            {
                // A late failed run may be due for retry just after midnight, before today's scheduled hour.
                var yesterday = day.AddDays(-1);
                if (state.PendingDay != yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) return;
                day = yesterday;
            }
            var stamp = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (string.CompareOrdinal(stamp, state.CompletedDay) <= 0 || state.RetryUtc > now) return;
            string? error = null;
            try { await backups.CreateScheduledAsync(day, cfg.AutoBackupKeep, ct); }
            catch (ApiException ex) when (ex.Status == 409) { return; } // manual snapshot in progress; try next tick
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Scheduled database backup for {Day} failed", stamp);
                error = "快照创建、校验或保留清理失败，请检查磁盘空间、目录权限及 Master 日志。";
            }
            await RecordAsync(state, stamp, now, error, ct);
        }
        finally { _tick.Release(); }
    }

    private async Task RecordAsync(BackupRunState state, string stamp, DateTime now, string? error, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var incident = state.OpenEventId;
        if (error is not null && incident is null)
        {
            var ev = new AlertEvent { NodeName = "Master", Rule = AlertRule.BackupFailure, Subject = "scheduled", Status = AlertEventStatus.Firing,
                Severity = AlertSeverity.Warning, Title = "[备份失败] Master", Message = error, StartedAt = now,
                DedupKey = "master:scheduled-backup", Notified = settings.Snapshot.AlertEnabled };
            db.AlertEvents.Add(ev);
            await db.SaveChangesAsync(ct);
            incident = ev.Id;
            if (ev.Notified) await dispatcher.StageAsync(db, new(ev, DeliveryKind.Firing, null), ct);
        }
        if (error is null && incident is not null)
        {
            var ev = await db.AlertEvents.FindAsync([incident.Value], ct);
            if (ev is not null)
            {
                ev.Status = AlertEventStatus.Resolved;
                ev.ResolvedAt = now;
                if (ev.Notified && settings.Snapshot.AlertEnabled)
                {
                    var recovery = new AlertEvent { Id = ev.Id, NodeName = ev.NodeName, Rule = ev.Rule, Subject = ev.Subject,
                        Status = ev.Status, Severity = ev.Severity, DedupKey = ev.DedupKey, StartedAt = ev.StartedAt, ResolvedAt = now,
                        Notified = true, Title = "[恢复] Master 定时备份", Message = $"{stamp} 数据库快照已通过校验。" };
                    await dispatcher.StageAsync(db, new(recovery, DeliveryKind.Recovery, null), ct);
                }
            }
            incident = null;
        }
        var next = error is null ? new BackupRunState(stamp, now, now) : state with
            { LastAttemptUtc = now, LastError = error, RetryUtc = now.AddMinutes(30), OpenEventId = incident, PendingDay = stamp };
        var row = await db.Settings.FindAsync([StateKey], ct);
        if (row is null) { row = new Setting { Key = StateKey }; db.Settings.Add(row); }
        row.Value = JsonSerializer.Serialize(next);
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _maybeOpenIncident = incident is not null;
    }

    private async Task CloseOpenIncidentIfDisabledAsync(DateTime now, CancellationToken ct)
    {
        if (settings.Snapshot.AutoBackupEnabled) return;
        var state = await StatusAsync(ct);
        if (state.OpenEventId is null && state.LastError is null && state.PendingDay is null && state.RetryUtc is null)
        {
            _maybeOpenIncident = false;
            return;
        }
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (state.OpenEventId is { } incident)
        {
            var ev = await db.AlertEvents.FindAsync([incident], ct);
            if (ev is not null && ev.Status == AlertEventStatus.Firing)
            {
                ev.Status = AlertEventStatus.Resolved;
                ev.ResolvedAt = now;
            }
        }
        var next = new BackupRunState(state.CompletedDay, state.LastAttemptUtc, state.LastSuccessUtc);
        var row = await db.Settings.FindAsync([StateKey], ct);
        if (row is null) { row = new Setting { Key = StateKey }; db.Settings.Add(row); }
        row.Value = JsonSerializer.Serialize(next);
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _maybeOpenIncident = false;
    }
}
