using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;

namespace SNM.Master.Auth;

/// <summary>Single-master session versions and the AdminHub recipients validated against them.</summary>
public sealed class AdminSessionState
{
    private sealed record Connection(int UserId, int Version, DateTime ExpiresAtUtc, Action Abort);
    private readonly object _gate = new();
    private readonly Dictionary<int, int> _versions = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;

    public AdminSessionState() : this(() => DateTime.UtcNow) { }
    internal AdminSessionState(Func<DateTime> utcNow) { _utcNow = utcNow; }

    public static bool TryReadClaims(ClaimsPrincipal? principal, out int userId, out int version)
    {
        version = -1;
        return int.TryParse(principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value, out userId) && userId > 0 &&
            int.TryParse(principal?.FindFirst(JwtTokenService.TokenVersionClaim)?.Value, out version) && version >= 0;
    }

    public static bool TryReadExpiry(ClaimsPrincipal? principal, out DateTime expiresAtUtc)
    {
        expiresAtUtc = DateTime.MaxValue;
        var raw = principal?.FindFirst(JwtRegisteredClaimNames.Exp)?.Value;
        if (string.IsNullOrEmpty(raw)) return false;
        if (!long.TryParse(raw, out var unixSec) || unixSec <= 0) return false;
        expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
        return true;
    }

    public bool TryGetVersion(int userId, out int version)
    {
        lock (_gate) return _versions.TryGetValue(userId, out version);
    }

    // A concurrent login or cache miss can return an older database snapshot. Never move a version backwards.
    public int ObserveVersion(int userId, int version)
    {
        List<Action> toAbort;
        lock (_gate)
        {
            if (_versions.TryGetValue(userId, out var known) && known >= version) return known;
            if (version < 0) return version;
            _versions[userId] = version;
            toAbort = [];
            foreach (var (id, connection) in _connections)
            {
                if (connection.UserId != userId || connection.Version >= version) continue;
                _connections.Remove(id);
                toAbort.Add(connection.Abort);
            }
        }
        // Remove recipients before signaling transports. No callbacks run while the registry is locked.
        foreach (var abort in toAbort) abort();
        return version;
    }

    public bool TryRegister(string connectionId, int userId, int version, Action abort) =>
        TryRegister(connectionId, userId, version, DateTime.MaxValue, abort);

    public bool TryRegister(string connectionId, int userId, int version, DateTime expiresAtUtc, Action abort)
    {
        var now = _utcNow();
        if (expiresAtUtc <= now) return false;
        lock (_gate) return _versions.TryGetValue(userId, out var current) && current == version &&
            _connections.TryAdd(connectionId, new(userId, version, expiresAtUtc, abort));
    }

    public bool IsCurrentConnection(string connectionId)
    {
        Action? expiredAbort = null;
        var now = _utcNow();
        lock (_gate)
        {
            if (!_connections.TryGetValue(connectionId, out var connection)) return false;
            if (_versions.TryGetValue(connection.UserId, out var current) && current == connection.Version && connection.ExpiresAtUtc > now)
                return true;
            _connections.Remove(connectionId);
            expiredAbort = connection.Abort;
        }
        expiredAbort?.Invoke();
        return false;
    }

    public void Remove(string connectionId) { lock (_gate) _connections.Remove(connectionId); }

    public string[] Recipients()
    {
        List<Action>? expired = null;
        string[] active;
        var now = _utcNow();
        lock (_gate)
        {
            foreach (var (id, connection) in _connections)
            {
                if (connection.ExpiresAtUtc > now && _versions.TryGetValue(connection.UserId, out var current) && current == connection.Version)
                    continue;
                _connections.Remove(id);
                (expired ??= []).Add(connection.Abort);
            }
            active = [.. _connections.Keys];
        }
        if (expired is not null)
        {
            foreach (var abort in expired) abort();
        }
        return active;
    }

    public int ConnectionCount { get { lock (_gate) return _connections.Count; } }
}
