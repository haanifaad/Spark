using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Browser;

public sealed record BrowserPinnedTarget(
    Uri Uri,
    string PunycodeHost,
    IReadOnlyList<IPAddress> PinnedAddresses,
    bool IsAllowed,
    string? BlockReason = null);

/// <summary>
/// Hardened Server-Side Request Forgery (SSRF) and DNS-pinning egress guard.
/// Resolves DNS immediately before connect and rejects loopback, RFC1918 private,
/// CGNAT, link-local / cloud metadata, local NIC IPs, and IPv6 transition tunnels.
/// </summary>
public static class BrowserSsrfGuard
{
    private static readonly string[] CloudMetadataHosts =
    [
        "169.254.169.254",
        "168.63.129.16",
        "metadata.google.internal",
        "metadata.azure.internal",
        "100.100.100.200"
    ];

    public static (bool IsAllowed, string? Reason) CheckUrl(string rawUrl, bool allowLoopbackTestExemption = false)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (false, "URL cannot be empty.");

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return (false, "Invalid URL format.");

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return (false, $"Disallowed scheme '{uri.Scheme}'. Only HTTP and HTTPS are permitted.");

        var host = NormalizePunycodeHost(uri.Host);
        if (string.IsNullOrWhiteSpace(host))
            return (false, "URL host cannot be empty.");

        if (!allowLoopbackTestExemption &&
            (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
             host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
             host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
             host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "Access to localhost or internal domains is prohibited.");
        }

        foreach (var meta in CloudMetadataHosts)
        {
            if (host.Equals(meta, StringComparison.OrdinalIgnoreCase))
                return (false, $"Access to cloud instance metadata host '{host}' is prohibited.");
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IsForbiddenIp(ip, allowLoopbackTestExemption))
                return (false, $"Access to private, loopback, metadata, or transition IP '{ip}' is prohibited.");
        }

        return (true, null);
    }

    public static async Task<BrowserPinnedTarget> ValidateAndResolveAsync(
        string rawUrl,
        Func<string, CancellationToken, Task<IPAddress[]>>? customDnsResolver = null,
        bool allowLoopbackTestExemption = false,
        CancellationToken ct = default)
    {
        var (syntaxOk, reason) = CheckUrl(rawUrl, allowLoopbackTestExemption);
        if (!syntaxOk)
        {
            Uri.TryCreate(rawUrl ?? string.Empty, UriKind.Absolute, out var badUri);
            return new BrowserPinnedTarget(
                badUri ?? new Uri("about:blank"),
                badUri?.Host ?? string.Empty,
                Array.Empty<IPAddress>(),
                false,
                reason);
        }

        var uri = new Uri(rawUrl.Trim());
        var host = NormalizePunycodeHost(uri.Host);

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsForbiddenIp(literalIp, allowLoopbackTestExemption))
            {
                return new BrowserPinnedTarget(uri, host, Array.Empty<IPAddress>(), false,
                    $"Resolved/literal IP '{literalIp}' is prohibited.");
            }
            return new BrowserPinnedTarget(uri, host, [literalIp], true);
        }

        IPAddress[] resolved;
        try
        {
            resolved = customDnsResolver != null
                ? await customDnsResolver(host, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new BrowserPinnedTarget(uri, host, Array.Empty<IPAddress>(), false,
                $"DNS resolution failed for '{host}': {ex.Message}");
        }

        if (resolved.Length == 0)
        {
            return new BrowserPinnedTarget(uri, host, Array.Empty<IPAddress>(), false,
                $"DNS returned zero addresses for '{host}'.");
        }

        var localNicIps = allowLoopbackTestExemption ? null : GetLocalInterfaceIps();
        foreach (var addr in resolved)
        {
            if (IsForbiddenIp(addr, allowLoopbackTestExemption) ||
                (localNicIps != null && localNicIps.Contains(addr)))
            {
                return new BrowserPinnedTarget(uri, host, Array.Empty<IPAddress>(), false,
                    $"DNS resolved host '{host}' to forbidden IP '{addr}' (anti-rebinding block).");
            }
        }

        return new BrowserPinnedTarget(uri, host, resolved, true);
    }

    public static HttpClient CreateSsrfSafeHttpClient(
        Func<string, CancellationToken, Task<IPAddress[]>>? customDnsResolver = null,
        bool allowLoopbackTestExemption = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (ctx, ct) =>
            {
                var scheme = ctx.DnsEndPoint.Port == 443 ? "https" : "http";
                var checkUri = $"{scheme}://{ctx.DnsEndPoint.Host}:{ctx.DnsEndPoint.Port}/";
                var pinned = await ValidateAndResolveAsync(
                    checkUri,
                    customDnsResolver,
                    allowLoopbackTestExemption,
                    ct).ConfigureAwait(false);

                if (!pinned.IsAllowed || pinned.PinnedAddresses.Count == 0)
                    throw new UnauthorizedAccessException(pinned.BlockReason ?? "SSRF egress denied.");

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(pinned.PinnedAddresses.ToArray(), ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    public static bool DomainMatches(string currentUrl, string allowedDomainPattern)
    {
        if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri)) return false;
        if (string.IsNullOrWhiteSpace(allowedDomainPattern)) return false;

        var host = NormalizePunycodeHost(uri.Host);
        var rawPattern = allowedDomainPattern.Trim().TrimStart('.');
        if (rawPattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = NormalizePunycodeHost(rawPattern[2..]);
            return host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);
        }

        var normalizedPattern = NormalizePunycodeHost(rawPattern);
        return host.Equals(normalizedPattern, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPrivateOrLoopback(IPAddress ip) => IsForbiddenIp(ip, allowLoopbackTestExemption: false);

    public static bool IsForbiddenIp(IPAddress ip, bool allowLoopbackTestExemption = false)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (allowLoopbackTestExemption && IPAddress.IsLoopback(ip))
            return false;

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.Equals(IPAddress.IPv6Any))
                return true;

            var v6 = ip.GetAddressBytes();
            // fc00::/7 Unique Local IPv6
            if ((v6[0] & 0xFE) == 0xFC) return true;

            // Teredo 2001:0000::/32 (tunnel transition mechanism -> prohibit / unwrap)
            if (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x00 && v6[3] == 0x00)
                return true;

            // NAT64 64:ff9b::/96 -> embedded IPv4 in last 4 bytes
            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xFF && v6[3] == 0x9B &&
                v6[4] == 0 && v6[5] == 0 && v6[6] == 0 && v6[7] == 0 &&
                v6[8] == 0 && v6[9] == 0 && v6[10] == 0 && v6[11] == 0)
            {
                var embeddedV4 = new IPAddress(new[] { v6[12], v6[13], v6[14], v6[15] });
                return IsForbiddenIp(embeddedV4, allowLoopbackTestExemption);
            }

            // NAT64 Local-Use 64:ff9b:1::/48 -> prohibited private translation space
            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xFF && v6[3] == 0x9B && v6[4] == 0x00 && v6[5] == 0x01)
                return true;

            // 6to4 2002::/16 -> embedded IPv4 in bytes [2..5]
            if (v6[0] == 0x20 && v6[1] == 0x02)
            {
                var embedded6to4 = new IPAddress(new[] { v6[2], v6[3], v6[4], v6[5] });
                return IsForbiddenIp(embedded6to4, allowLoopbackTestExemption);
            }

            return false;
        }

        var b = ip.GetAddressBytes();
        if (b.Length != 4) return true;

        // 0.0.0.0/8 ("this network")
        if (b[0] == 0) return true;
        // 10.0.0.0/8 (RFC1918)
        if (b[0] == 10) return true;
        // 100.64.0.0/10 (Carrier-Grade NAT RFC6598)
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
        // 127.0.0.0/8 (Loopback)
        if (b[0] == 127) return true;
        // 169.254.0.0/16 (Link-Local / AWS & GCP IMDS)
        if (b[0] == 169 && b[1] == 254) return true;
        // 168.63.129.16 (Azure WireServer / Metadata)
        if (b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16) return true;
        // 172.16.0.0/12 (RFC1918)
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        // 192.168.0.0/16 (RFC1918)
        if (b[0] == 192 && b[1] == 168) return true;
        // 224.0.0.0/4 Multicast & 240+/reserved
        if (b[0] >= 224) return true;

        return false;
    }

    private static string NormalizePunycodeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return string.Empty;
        var clean = host.Trim().Trim('[', ']');
        try
        {
            return new IdnMapping().GetAscii(clean).ToLowerInvariant();
        }
        catch
        {
            return clean.ToLowerInvariant();
        }
    }

    private static HashSet<IPAddress> GetLocalInterfaceIps()
    {
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                    set.Add(uni.Address);
            }
        }
        catch { }
        return set;
    }
}
