using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using SNM.Agent.Logging;
using SNM.Contracts;
using SNM.Contracts.Dtos;

namespace SNM.Agent.Net;

internal static class ProbeRunner
{
    internal static bool IsDisallowedProbeAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0 || (b[0] == 169 && b[1] == 254);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal;
        }
        return true;
    }

    internal static IPAddress[] SelectCandidates(IPAddress[] addresses)
    {
        IPAddress? v4 = null;
        IPAddress? v6 = null;
        foreach (var raw in addresses)
        {
            if (IsDisallowedProbeAddress(raw)) continue;
            var ip = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            if (ip.AddressFamily == AddressFamily.InterNetwork) v4 ??= ip;
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6) v6 ??= ip;
            if (v4 is not null && v6 is not null) break;
        }
        if (v4 is not null && v6 is not null) return [v4, v6];
        if (v4 is not null) return [v4];
        if (v6 is not null) return [v6];
        return [];
    }

    private static bool ShouldFallbackToNextFamily(SocketError error) =>
        error is SocketError.NetworkUnreachable
            or SocketError.HostUnreachable
            or SocketError.AddressFamilyNotSupported
            or SocketError.NetworkDown;

    private static bool ShouldFallbackToNextFamily(IPStatus status) =>
        status is IPStatus.DestinationNetworkUnreachable
            or IPStatus.DestinationHostUnreachable
            or IPStatus.NoResources;

    private static void EnsureNativeIcmpSocket(AddressFamily family)
    {
        var proto = family == AddressFamily.InterNetworkV6 ? ProtocolType.IcmpV6 : ProtocolType.Icmp;
        try
        {
            // Unprivileged ICMP (Linux net.ipv4.ping_group_range) uses DGRAM sockets; prefer it over CAP_NET_RAW.
            using var dgram = new Socket(family, SocketType.Dgram, proto);
            return;
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }

        using var raw = new Socket(family, SocketType.Raw, proto);
    }

    // Direct node network only. The Master's HTTP/SOCKS proxy does not apply to measurements.
    internal static async Task<ProbeResultDto> MeasureAsync(ProbeTargetDto t, CancellationToken ct)
    {
        var result = new ProbeResultDto { Id = t.Id, Revision = t.Revision, Status = 2 };
        if (t.Kind > 1 || t.TimeoutMs is < 200 or > 10000 || t.IntervalSec is < 10 or > 3600
            || string.IsNullOrEmpty(t.Address) || t.Address.Length > 253 || (t.Kind == 1 && t.Port == 0)) return result;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(t.TimeoutMs);
        try
        {
            var resolved = IPAddress.TryParse(t.Address, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(t.Address, timeout.Token);
            var candidates = SelectCandidates(resolved);
            if (candidates.Length == 0) return result;

            for (var i = 0; i < candidates.Length; i++)
            {
                var address = candidates[i];
                var hasFallback = i + 1 < candidates.Length;
                try
                {
                    var start = Stopwatch.GetTimestamp();
                    if (t.Kind == 0)
                    {
                        // On Unix, Ping can otherwise fall back to an external ping executable.
                        // Require native ICMP socket support (unprivileged DGRAM or RAW) explicitly.
                        if (!OperatingSystem.IsWindows()) EnsureNativeIcmpSocket(address.AddressFamily);
                        using var ping = new Ping();
                        var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(t.TimeoutMs), cancellationToken: timeout.Token);
                        if (reply.Status == IPStatus.Success)
                        {
                            result.Status = 0;
                            var elapsedUs = (int)Math.Clamp(Stopwatch.GetElapsedTime(start).TotalMicroseconds, 1, 10_000_000);
                            result.Microseconds = reply.RoundtripTime > 0
                                ? (int)Math.Min(reply.RoundtripTime * 1000, 10_000_000)
                                : elapsedUs;
                            return result;
                        }
                        if (hasFallback && ShouldFallbackToNextFamily(reply.Status)) continue;
                        result.Status = reply.Status == IPStatus.TimedOut ? (byte)1 : (byte)2;
                        return result;
                    }
                    else
                    {
                        using var tcp = new TcpClient(address.AddressFamily);
                        await tcp.ConnectAsync(address, t.Port, timeout.Token);
                        result.Status = 0;
                        result.Microseconds = (int)Math.Clamp(Stopwatch.GetElapsedTime(start).TotalMicroseconds, 0, 10_000_000);
                        return result;
                    }
                }
                catch (SocketException ex) when (hasFallback && ShouldFallbackToNextFamily(ex.SocketErrorCode))
                {
                    continue;
                }
                catch (PingException ex) when (hasFallback && ex.InnerException is SocketException se && ShouldFallbackToNextFamily(se.SocketErrorCode))
                {
                    continue;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result.Status = 1; }
        catch (OperationCanceledException) { throw; }
        catch (PlatformNotSupportedException) { result.Status = 3; }
        catch (UnauthorizedAccessException) { result.Status = 3; }
        catch (PingException ex) { result.Status = ex.InnerException is SocketException { SocketErrorCode: SocketError.AccessDenied } ? (byte)3 : (byte)2; }
        catch (SocketException ex) { result.Status = ex.SocketErrorCode == SocketError.AccessDenied ? (byte)3 : (byte)2; }
        catch (ArgumentException) { result.Status = 2; }
        catch (Exception) when (!ct.IsCancellationRequested) { result.Status = 2; }
        return result;
    }

    internal static async Task RunAsync(HubConnection conn, CancellationToken ct)
    {
        ProbeTargetDto[] targets = [];
        var next = new ConcurrentDictionary<(int Id, string Revision), long>();
        long refreshed = 0;
        while (!ct.IsCancellationRequested)
        {
            if (refreshed == 0 || Stopwatch.GetElapsedTime(refreshed).TotalSeconds >= 30)
            {
                try
                {
                    using var fetch = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    fetch.CancelAfter(TimeSpan.FromSeconds(10));
                    var config = await conn.InvokeAsync<ProbeConfigDto?>(AgentHubMethods.GetProbes, fetch.Token);
                    targets = config?.Targets ?? [];
                    if (targets.Length > 16) targets = [];
                    var active = targets.Select(t => (t.Id, t.Revision)).ToHashSet();
                    foreach (var key in next.Keys)
                    {
                        if (!active.Contains(key)) next.TryRemove(key, out _);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    targets = []; // Stop probing when configuration cannot be refreshed.
                    AgentLog.Debug($"Probe configuration unavailable ({ex.Message}); performance reporting remains active.");
                }
                refreshed = Stopwatch.GetTimestamp();
            }
            var due = targets.Where(t => !next.TryGetValue((t.Id, t.Revision), out var at) || Stopwatch.GetElapsedTime(at).TotalSeconds >= t.IntervalSec).ToArray();
            if (due.Length > 0)
            {
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (target, token) =>
                {
                    var key = (target.Id, target.Revision);
                    var result = await MeasureAsync(target, token);
                    next[key] = Stopwatch.GetTimestamp();
                    try
                    {
                        using var send = CancellationTokenSource.CreateLinkedTokenSource(token);
                        send.CancelAfter(TimeSpan.FromSeconds(10));
                        await conn.SendAsync(AgentHubMethods.ProbeResult, result, send.Token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        AgentLog.Debug($"Probe result send failed for target {target.Id}: {ex.Message}");
                    }
                });
            }
            await Task.Delay(1000, ct);
        }
    }
}
