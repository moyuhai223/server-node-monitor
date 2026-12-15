using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;

namespace SNM.Master.Auth;

/// <summary>
/// Issues short-lived (30s), single-use tickets for /hubs/admin handshakes so long-lived admin JWTs
/// never appear in reverse-proxy WebSocket query string access logs.
/// </summary>
public sealed class AdminHubTicketService
{
    public const string TicketPrefix = "snmt_";
    public static readonly TimeSpan TicketTtl = TimeSpan.FromSeconds(30);
    private const int MaxEntries = 4096;

    private sealed record Entry(int UserId, string Username, int TokenVersion, DateTime AccessTokenExpiresAtUtc, DateTime TicketExpiresAtUtc);

    private readonly ConcurrentDictionary<string, Entry> _tickets = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;

    public AdminHubTicketService() : this(() => DateTime.UtcNow) { }
    internal AdminHubTicketService(Func<DateTime> utcNow) { _utcNow = utcNow; }

    public string Issue(ClaimsPrincipal principal, out int expiresInSeconds)
    {
        if (!AdminSessionState.TryReadClaims(principal, out var userId, out var version))
            throw new InvalidOperationException("Invalid admin principal");
        var username = principal.Identity?.Name ?? "admin";
        var now = _utcNow();
        var accessExp = AdminSessionState.TryReadExpiry(principal, out var exp) ? exp : now.AddMinutes(30);
        if (_tickets.Count >= MaxEntries / 2) Prune(now);
        var ticket = TicketPrefix + Tokens.RandomBase64Url();
        var ticketExp = now.Add(TicketTtl);
        if (ticketExp > accessExp) ticketExp = accessExp;
        _tickets[ticket] = new Entry(userId, username, version, accessExp, ticketExp);
        expiresInSeconds = Math.Max(1, (int)Math.Ceiling((ticketExp - now).TotalSeconds));
        return ticket;
    }

    public bool TryRedeem(string ticket, out int userId, out int tokenVersion, out ClaimsPrincipal? principal)
    {
        userId = 0;
        tokenVersion = -1;
        principal = null;
        if (!ticket.StartsWith(TicketPrefix, StringComparison.Ordinal) || !_tickets.TryRemove(ticket, out var entry))
            return false;
        var now = _utcNow();
        if (entry.TicketExpiresAtUtc <= now || entry.AccessTokenExpiresAtUtc <= now)
            return false;
        userId = entry.UserId;
        tokenVersion = entry.TokenVersion;
        var expUnix = new DateTimeOffset(entry.AccessTokenExpiresAtUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, entry.UserId.ToString()),
            new Claim(ClaimTypes.Name, entry.Username),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim(JwtTokenService.TokenVersionClaim, entry.TokenVersion.ToString()),
            new Claim(JwtRegisteredClaimNames.Exp, expUnix.ToString()),
        ], JwtBearerDefaults.AuthenticationScheme);
        principal = new ClaimsPrincipal(identity);
        return true;
    }

    private void Prune(DateTime now)
    {
        foreach (var (k, v) in _tickets)
        {
            if (v.TicketExpiresAtUtc <= now) _tickets.TryRemove(k, out _);
        }
    }
}
