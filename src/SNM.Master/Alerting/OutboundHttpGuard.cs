using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using SNM.Master.Options;

namespace SNM.Master.Alerting;

/// <summary>SSRF, redirect, header and response-size guard for outbound notification HTTP calls.</summary>
public static partial class OutboundHttpGuard
{
    public const int MaxResponseBytes = 8192;

    private static readonly HashSet<string> BlockedWebhookHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Host",
        "Content-Length",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Upgrade",
        "Proxy-Authorization",
        "TE",
        "Trailer",
    };

    public static bool IsBlockedWebhookHeader(string name) =>
        string.IsNullOrWhiteSpace(name)
        || name.Length > 64
        || name.IndexOfAny(['\r', '\n', ':']) >= 0
        || BlockedWebhookHeaders.Contains(name)
        || name.StartsWith("X-SNM-", StringComparison.OrdinalIgnoreCase);

    public static bool HasHeaderLineBreak(string? value) =>
        value is not null && value.IndexOfAny(['\r', '\n']) >= 0;

    public static IReadOnlyList<System.Net.IPNetwork> ParseCidrs(IEnumerable<string>? cidrs)
    {
        if (cidrs is null) return [];
        var list = new List<System.Net.IPNetwork>();
        foreach (var raw in cidrs)
        {
            if (System.Net.IPNetwork.TryParse(raw.Trim(), out var net)) list.Add(net);
        }
        return list;
    }

    public static bool IsAddressAllowed(IPAddress ip, bool allowPrivate, IReadOnlyList<System.Net.IPNetwork> allowedCidrs)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (allowPrivate) return true;
        for (var i = 0; i < allowedCidrs.Count; i++)
        {
            if (allowedCidrs[i].Contains(ip)) return true;
        }
        return Services.GeoIpService.IsPublic(ip);
    }

    /// <summary>Fast-fail check on configured webhook URLs before saving or sending.</summary>
    public static bool IsUrlHostAllowed(Uri uri, SnmOptions.WebhookOptions options)
    {
        if (options.AllowPrivate) return true;
        var host = uri.DnsSafeHost.Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IPAddress.TryParse(host, out var ip))
            return IsAddressAllowed(ip, allowPrivate: false, ParseCidrs(options.AllowedCidrs));
        return true;
    }

    public static SocketsHttpHandler CreateNotifyHandler(SnmOptions.WebhookOptions options)
    {
        var allowPrivate = options.AllowPrivate;
        var allowedCidrs = ParseCidrs(options.AllowedCidrs);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literal))
                    addresses = [literal];
                else
                    addresses = await Dns.GetHostAddressesAsync(host, ct);

                if (addresses.Length == 0)
                    throw new HttpRequestException($"无法解析目标主机: {host}");

                foreach (var addr in addresses)
                {
                    if (!IsAddressAllowed(addr, allowPrivate, allowedCidrs))
                        throw new HttpRequestException("目标地址不允许访问非公网或保留网段 IP");
                }

                Exception? lastError = null;
                foreach (var addr in addresses)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(addr, context.DnsEndPoint.Port, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                }
                throw lastError ?? new HttpRequestException($"无法连接到目标主机: {host}");
            },
        };
    }

    public static async Task<string> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buf = new byte[Math.Min(4096, Math.Max(256, maxBytes))];
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        var remaining = maxBytes;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, remaining)), ct);
            if (read <= 0) break;
            ms.Write(buf, 0, read);
            remaining -= read;
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public static string ScrubSecrets(string message) => BotTokenInUrl().Replace(message, "/bot****/");

    [GeneratedRegex(@"/bot\d+:[A-Za-z0-9_-]+/", RegexOptions.CultureInvariant)]
    private static partial Regex BotTokenInUrl();
}
