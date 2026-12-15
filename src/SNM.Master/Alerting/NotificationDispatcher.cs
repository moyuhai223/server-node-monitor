using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SNM.Contracts;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Services;

namespace SNM.Master.Alerting;

public sealed class TelegramConfig
{
    public string BotToken { get; set; } = "";
    public string ChatId { get; set; } = "";
    public string ParseMode { get; set; } = "HTML";
    public bool DisableNotification { get; set; }
    public long? MessageThreadId { get; set; }
}

public sealed class WebhookConfig
{
    public string ContentType { get; set; } = "application/json";
    public string Url { get; set; } = "";
    public string Method { get; set; } = "POST";
    public string? Secret { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? BodyTemplate { get; set; }
    public int TimeoutSec { get; set; } = 10;
}

public static class ChannelTypes
{
    public const string Telegram = "telegram";
    public const string Webhook = "webhook";
}

public sealed record DeliveryResult(bool Ok, int StatusCode, string? Error, int ElapsedMs, string? Response, TimeSpan? RetryAfter = null);

public sealed record NotificationJob(AlertEvent Event, int Kind, Node? Node);

public static class DeliveryKind
{
    public const int Firing = 1;
    public const int Recovery = 2;
    public const int Test = 3;
}

/// <summary>Delivers alert events to enabled channels with retries and records every attempt (docs/DATA.md 5.4).</summary>
public sealed class NotificationDispatcher(IDbContextFactory<SnmDbContext> dbFactory, IHttpClientFactory httpFactory, SettingsService settings, ILogger<NotificationDispatcher> logger)
    : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // Only in-flight work is held in memory. One request per channel, at most eight globally.
    private const int MaxConcurrentChannels = 8;
    private readonly Dictionary<int, Task> _active = new();
    public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)];
    private int _pending;
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>Add delivery rows inside the caller's event transaction; returns true when at least one row was staged.</summary>
    internal async Task<bool> StageAsync(SnmDbContext db, NotificationJob job, CancellationToken ct)
    {
        var queuedAt = DateTime.UtcNow;
        if (job.Event.NodeId is { } nodeId && await db.Nodes.AnyAsync(n => n.Id == nodeId && n.MaintenanceUntilUtc > queuedAt, ct)) return false;
        var channels = await db.NotificationChannels.AsNoTracking().Where(c => c.Enabled).ToListAsync(ct);
        var matched = channels.Where(c => (c.RuleMask == 0 || (c.RuleMask & (1 << job.Event.Rule)) != 0) && job.Event.Severity >= c.MinSeverity).ToList();
        if (matched.Count == 0) return false;
        var n = job.Node;
        var snapshot = n is null ? null : new Node { Id = n.Id, PublicName = n.PublicName, AdminRemark = n.AdminRemark,
            CountryCodeAuto = n.CountryCodeAuto, CountryCodeOverride = n.CountryCodeOverride };
        var payload = JsonSerializer.Serialize(job with { Node = snapshot }, JsonOpts);
        var now = DateTime.UtcNow;
        foreach (var channel in matched)
            db.NotificationOutbox.Add(new NotificationOutbox { EventId = job.Event.Id, ChannelId = channel.Id,
                Kind = job.Kind, Payload = payload, CreatedAt = now, NextAttemptAt = now });
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var busy = false;
                try { busy = await PumpAsync(DateTime.UtcNow, stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Outbox polling failed; retained jobs will retry"); }
                await Task.Delay(busy ? 100 : 1000, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(_active.Values); }
    }

    // Single scheduler owner. In-flight tasks survive ticks, so one slow channel never stalls the next tick.
    internal async Task<bool> PumpAsync(DateTime now, CancellationToken ct)
    {
        foreach (var key in _active.Where(x => x.Value.IsCompleted).Select(x => x.Key).ToArray())
        { await _active[key]; _active.Remove(key); }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        Volatile.Write(ref _pending, await db.NotificationOutbox.CountAsync(x => x.Status == 0, ct));
        if (_active.Count >= MaxConcurrentChannels) return true;
        var active = _active.Keys.ToArray();
        var due = await db.NotificationOutbox.AsNoTracking()
            .Where(x => x.Status == 0 && x.NextAttemptAt <= now && !active.Contains(x.ChannelId)
                && db.NotificationChannels.Any(c => c.Id == x.ChannelId && c.Enabled)
                && !db.NotificationOutbox.Any(prev => prev.Status == 0 && prev.ChannelId == x.ChannelId
                    && prev.EventId == x.EventId && prev.Id < x.Id))
            .GroupBy(x => x.ChannelId).Select(g => new { ChannelId = g.Key, Next = g.Min(x => x.NextAttemptAt) })
            .OrderBy(x => x.Next).ThenBy(x => x.ChannelId).Take(MaxConcurrentChannels - _active.Count)
            .Select(x => x.ChannelId).ToArrayAsync(ct);
        foreach (var id in due) _active[id] = DeliverOneAsync(id, now, ct);
        return due.Length > 0 || _active.Count > 0;
    }

    internal Task WaitForInFlightAsync() => Task.WhenAll(_active.Values);

    private async Task DeliverOneAsync(int channelId, DateTime now, CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var channel = await db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == channelId && c.Enabled, ct);
            if (channel is null) return;
            var row = await db.NotificationOutbox.Where(x => x.ChannelId == channelId && x.Status == 0 && x.NextAttemptAt <= now
                && !db.NotificationOutbox.Any(prev => prev.Status == 0 && prev.ChannelId == channelId && prev.EventId == x.EventId && prev.Id < x.Id))
                .OrderBy(x => x.NextAttemptAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (row is null) return;
            var checkedAt = DateTime.UtcNow;
            if (await db.AlertEvents.Where(e => e.Id == row.EventId).Join(db.Nodes, e => e.NodeId, n => (int?)n.Id, (e, n) => n)
                .AnyAsync(n => n.MaintenanceUntilUtc > checkedAt, ct))
            {
                await db.NotificationOutbox.Where(x => x.Id == row.Id && x.Status == 0).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, 3), ct);
                return;
            }
            // A maintenance API transaction may already have suppressed the selected row.
            if (!await db.NotificationOutbox.AsNoTracking().AnyAsync(x => x.Id == row.Id && x.Status == 0, ct)) return;
            DeliveryResult result;
            var invalidPayload = false;
            try
            {
                var job = JsonSerializer.Deserialize<NotificationJob>(row.Payload, JsonOpts);
                if (job?.Event is null) throw new JsonException("Invalid notification payload");
                result = await SendAsync(channel, job.Event, job.Node, ct, row.DeliveryId);
            }
            catch (JsonException)
            {
                invalidPayload = true;
                result = new DeliveryResult(false, 0, "Invalid persisted notification payload", 0, null);
            }
            // Sending and committing cannot be atomic: on interruption this same DeliveryId may be retried.
            // Re-read after HTTP so deleting a channel while a request is in flight does not resurrect it.
            db.ChangeTracker.Clear();
            row = await db.NotificationOutbox.SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (row is null) return;
            row.Attempts++;
            db.NotificationDeliveries.Add(new NotificationDelivery { EventId = row.EventId, ChannelId = channel.Id,
                ChannelName = channel.Name, Kind = row.Kind, Attempt = row.Attempts, Ok = result.Ok,
                StatusCode = result.StatusCode, Error = result.Error is null ? null : Truncate(result.Error),
                ElapsedMs = result.ElapsedMs, CreatedAt = DateTime.UtcNow });
            var trackedChannel = await db.NotificationChannels.FindAsync([channelId], ct);
            if (trackedChannel is null) return;
            trackedChannel.LastError = result.Ok ? null : Truncate(result.Error ?? "Delivery failed");
            if (result.Ok) { trackedChannel.LastSuccessAt = DateTime.UtcNow; db.NotificationOutbox.Remove(row); }
            else if (row.Status == 0)
            {
                if (invalidPayload || row.Attempts > RetryDelays.Length) row.Status = 2;
                else
                {
                    var baseDelay = RetryDelays[row.Attempts - 1];
                    var delay = result.RetryAfter is { } ra && ra > baseDelay ? ra : baseDelay;
                    row.NextAttemptAt = DateTime.UtcNow.Add(delay);
                }
            }
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the pending row remains durable */ }
        catch (Exception ex) { logger.LogError(ex, "Notification delivery failed; outbox for channel {Channel} retained", channelId); }
    }

    private async Task RecordAsync(NotificationChannel channel, long? eventId, int kind, int attempt, DeliveryResult r, CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.NotificationDeliveries.Add(new NotificationDelivery
            {
                EventId = eventId, ChannelId = channel.Id, ChannelName = channel.Name, Kind = kind, Attempt = attempt,
                Ok = r.Ok, StatusCode = r.StatusCode, Error = r.Error is null ? null : (r.Error.Length > 500 ? r.Error[..500] : r.Error),
                ElapsedMs = r.ElapsedMs, CreatedAt = DateTime.UtcNow,
            });
            var now = DateTime.UtcNow;
            var err = r.Ok ? null : (r.Error is null ? null : (r.Error.Length > 500 ? r.Error[..500] : r.Error));
            await db.NotificationChannels.Where(c => c.Id == channel.Id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LastSuccessAt, c => r.Ok ? now : c.LastSuccessAt)
                .SetProperty(c => c.LastError, err), ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "could not record delivery");
        }
    }

    /// <summary>Sends a synthetic test event through the channel (used by the API); records a delivery when the channel is saved (Id > 0).</summary>
    public async Task<DeliveryResult> TestAsync(NotificationChannel channel, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var ev = new AlertEvent
        {
            Id = 0, NodeId = null, NodeName = "TEST", Rule = AlertRule.Offline, Subject = "", Status = AlertEventStatus.Firing, Severity = AlertSeverity.Info,
            Title = "[测试] Server Node Monitor", Message = $"这是一条来自 {settings.Snapshot.SiteTitle} 的测试通知,渠道「{channel.Name}」配置正常。",
            Value = 0, Threshold = 0, DedupKey = "test", StartedAt = now, Notified = true,
        };
        var result = await SendAsync(channel, ev, null, ct);
        if (channel.Id > 0)
        {
            await RecordAsync(channel, null, DeliveryKind.Test, 1, result, ct);
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                await db.NotificationChannels.Where(c => c.Id == channel.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastTestAt, now), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "could not record test time"); }
        }
        return result;
    }

    public async Task<DeliveryResult> SendAsync(NotificationChannel channel, AlertEvent ev, Node? node, CancellationToken ct, string? deliveryId = null)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return channel.Type switch
            {
                ChannelTypes.Telegram => await SendTelegramAsync(channel, ev, node, sw, ct),
                ChannelTypes.Webhook => await SendWebhookAsync(channel, ev, node, sw, ct, deliveryId),
                _ => new DeliveryResult(false, 0, $"unknown channel type {channel.Type}", (int)sw.ElapsedMilliseconds, null),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DeliveryResult(false, 0, "请求超时", (int)sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DeliveryResult(false, 0, OutboundHttpGuard.ScrubSecrets(ex.Message), (int)sw.ElapsedMilliseconds, null);
        }
    }

    private async Task<DeliveryResult> SendTelegramAsync(NotificationChannel channel, AlertEvent ev, Node? node, Stopwatch sw, CancellationToken ct)
    {
        var cfg = JsonSerializer.Deserialize<TelegramConfig>(channel.ConfigJson, JsonOpts) ?? new TelegramConfig();
        if (string.IsNullOrWhiteSpace(cfg.BotToken) || string.IsNullOrWhiteSpace(cfg.ChatId))
            return new DeliveryResult(false, 0, "Telegram 配置缺少 botToken 或 chatId", 0, null);
        var tz = settings.Snapshot.TimeZone;
        var text = string.Equals(cfg.ParseMode, "HTML", StringComparison.OrdinalIgnoreCase)
            ? AlertTexts.TelegramHtml(ev, node, tz, settings.Snapshot.SiteTitle)
            : AlertTexts.PlainText(ev, node, tz);
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = cfg.ChatId,
            ["text"] = text,
            ["disable_web_page_preview"] = true,
            ["disable_notification"] = cfg.DisableNotification,
        };
        if (!string.IsNullOrWhiteSpace(cfg.ParseMode) && cfg.ParseMode != "none") payload["parse_mode"] = cfg.ParseMode;
        if (cfg.MessageThreadId is { } thread) payload["message_thread_id"] = thread;

        var http = httpFactory.CreateClient("notify");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.telegram.org/bot{cfg.BotToken}/sendMessage")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json"),
        };
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var body = await OutboundHttpGuard.ReadBoundedAsync(resp.Content, OutboundHttpGuard.MaxResponseBytes, cts.Token);
        var ok = resp.IsSuccessStatusCode && body.Contains("\"ok\":true", StringComparison.Ordinal);
        return new DeliveryResult(ok, (int)resp.StatusCode, ok ? null : Truncate(body), (int)sw.ElapsedMilliseconds, Truncate(body), ok ? null : ParseRetryAfter(resp));
    }

    private async Task<DeliveryResult> SendWebhookAsync(NotificationChannel channel, AlertEvent ev, Node? node, Stopwatch sw, CancellationToken ct, string? deliveryId)
    {
        var cfg = JsonSerializer.Deserialize<WebhookConfig>(channel.ConfigJson, JsonOpts) ?? new WebhookConfig();
        if (cfg.ContentType is not ("application/json" or "text/plain" or "text/markdown"))
            return new DeliveryResult(false, 0, "Webhook 正文类型无效", 0, null);
        if (!Uri.TryCreate(cfg.Url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return new DeliveryResult(false, 0, "Webhook URL 无效", 0, null);

        var s = settings.Snapshot;
        var eventName = ev.Id == 0 ? "test" : ev.Status == AlertEventStatus.Resolved ? "alert.resolved" : "alert.firing";
        var text = AlertTexts.PlainText(ev, node, s.TimeZone);
        var siteUrl = s.PublicBaseUrl.Length > 0 ? s.PublicBaseUrl + "/admin/" : "";
        string body;
        if (!string.IsNullOrWhiteSpace(cfg.BodyTemplate))
        {
            body = RenderTemplate(cfg.BodyTemplate, new Dictionary<string, string?>
            {
                ["event"] = eventName, ["id"] = ev.Id.ToString(), ["rule"] = AlertTexts.RuleSlug(ev.Rule), ["severity"] = AlertTexts.SeverityName(ev.Severity),
                ["status"] = ev.Status == AlertEventStatus.Resolved ? "resolved" : "firing", ["title"] = ev.Title, ["message"] = ev.Message, ["text"] = text,
                ["value"] = ev.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                ["threshold"] = ev.Threshold.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                ["node.id"] = (node?.Id ?? ev.NodeId)?.ToString(), ["node.name"] = node?.PublicName ?? ev.NodeName, ["node.remark"] = node?.AdminRemark,
                ["node.countryCode"] = node?.CountryCodeOverride ?? node?.CountryCodeAuto ?? "",
                ["startedAt"] = ev.StartedAt.ToString("O"), ["resolvedAt"] = ev.ResolvedAt?.ToString("O"),
                ["site.title"] = s.SiteTitle, ["site.url"] = siteUrl,
            }, jsonEscape: cfg.ContentType == "application/json");
        }
        else if (cfg.ContentType != "application/json")
        {
            body = text;
        }
        else
        {
            body = JsonSerializer.Serialize(new
            {
                @event = eventName,
                id = ev.Id,
                rule = AlertTexts.RuleSlug(ev.Rule),
                severity = AlertTexts.SeverityName(ev.Severity),
                status = ev.Status == AlertEventStatus.Resolved ? "resolved" : "firing",
                title = ev.Title,
                message = ev.Message,
                text,
                value = ev.Value,
                threshold = ev.Threshold,
                node = new { id = node?.Id ?? ev.NodeId, name = node?.PublicName ?? ev.NodeName, remark = node?.AdminRemark, countryCode = node?.CountryCodeOverride ?? node?.CountryCodeAuto ?? "" },
                startedAt = ev.StartedAt,
                resolvedAt = ev.ResolvedAt,
                site = new { title = s.SiteTitle, url = siteUrl },
            }, JsonOpts);
        }

        var http = httpFactory.CreateClient("notify");
        using var req = new HttpRequestMessage(string.Equals(cfg.Method, "PUT", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Put : HttpMethod.Post, uri)
        {
            Content = new StringContent(body, Encoding.UTF8, cfg.ContentType),
        };
        // VoceChat requires the exact text media type without charset parameters.
        // StringContent has already encoded the payload as UTF-8.
        if (cfg.ContentType is "text/plain" or "text/markdown")
            req.Content.Headers.ContentType = new MediaTypeHeaderValue(cfg.ContentType);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("snm-master", typeof(NotificationDispatcher).Assembly.GetName().Version?.ToString(3) ?? "1.0"));
        req.Headers.TryAddWithoutValidation("X-SNM-Event", eventName);
        req.Headers.TryAddWithoutValidation("X-SNM-Delivery", deliveryId ?? Guid.NewGuid().ToString("N"));
        req.Headers.TryAddWithoutValidation("X-SNM-Timestamp", ts);
        if (!string.IsNullOrEmpty(cfg.Secret))
        {
            var sig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(cfg.Secret), Encoding.UTF8.GetBytes(ts + "." + body)));
            req.Headers.TryAddWithoutValidation("X-SNM-Signature", "sha256=" + sig);
        }
        if (cfg.Headers is not null)
        {
            foreach (var (k, v) in cfg.Headers.Take(10))
            {
                if (OutboundHttpGuard.IsBlockedWebhookHeader(k) || OutboundHttpGuard.HasHeaderLineBreak(v)) continue;
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSec, 3, 60)));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var respBody = await OutboundHttpGuard.ReadBoundedAsync(resp.Content, OutboundHttpGuard.MaxResponseBytes, cts.Token);
        var ok = resp.IsSuccessStatusCode;
        return new DeliveryResult(ok, (int)resp.StatusCode, ok ? null : $"HTTP {(int)resp.StatusCode}: {Truncate(respBody)}", (int)sw.ElapsedMilliseconds, Truncate(respBody), ok ? null : ParseRetryAfter(resp));
    }

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage resp)
    {
        if ((int)resp.StatusCode is not (429 or 503)) return null;
        var ra = resp.Headers.RetryAfter;
        if (ra is null) return null;
        TimeSpan? raw = ra.Delta ?? (ra.Date is { } dt ? dt - DateTimeOffset.UtcNow : null);
        if (raw is not { } d) return null;
        if (d < TimeSpan.FromSeconds(1)) return TimeSpan.FromSeconds(1);
        if (d > TimeSpan.FromSeconds(600)) return TimeSpan.FromSeconds(600);
        return d;
    }

    /// <summary>{{placeholder}} substitution; JSON values are escaped, text/Markdown values are preserved.</summary>
    public static string RenderTemplate(string template, IReadOnlyDictionary<string, string?> values, bool jsonEscape = true)
    {
        var sb = new StringBuilder(template.Length + 64);
        var i = 0;
        while (i < template.Length)
        {
            var start = template.IndexOf("{{", i, StringComparison.Ordinal);
            if (start < 0) { sb.Append(template, i, template.Length - i); break; }
            var end = template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end < 0) { sb.Append(template, i, template.Length - i); break; }
            sb.Append(template, i, start - i);
            var key = template[(start + 2)..end].Trim();
            if (values.TryGetValue(key, out var v))
            {
                if (jsonEscape)
                {
                    var escaped = JsonSerializer.Serialize(v ?? "");
                    sb.Append(escaped, 1, escaped.Length - 2);
                }
                else sb.Append(v);
            }
            i = end + 2;
        }
        return sb.ToString();
    }

    private static string? Truncate(string? s) => s is null ? null : s.Length <= 1000 ? s : s[..1000];

    /// <summary>Masks secrets for API output.</summary>
    public static string MaskConfig(string type, string configJson)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(configJson)?.AsObject();
            if (node is null) return "{}";
            if (type == ChannelTypes.Telegram && node["botToken"] is { } t)
            {
                var v = t.GetValue<string>();
                node["botToken"] = v.Length > 6 ? v[..4] + "****" : "****";
            }
            if (type == ChannelTypes.Webhook)
            {
                if (node["secret"] is { } sec && !string.IsNullOrEmpty(sec.GetValue<string>())) node["secret"] = "****";
                if (node["headers"] is System.Text.Json.Nodes.JsonObject hdrs)
                {
                    foreach (var key in hdrs.Select(kv => kv.Key).ToArray())
                    {
                        var val = hdrs[key]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(val)) hdrs[key] = "****";
                    }
                }
            }
            return node.ToJsonString();
        }
        catch (JsonException)
        {
            return "{}";
        }
    }
}
