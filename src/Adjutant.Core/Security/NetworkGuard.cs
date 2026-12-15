using System.Net;
using System.Net.Sockets;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;

namespace Adjutant.Core.Security;

/// <summary>
/// Connect-time guard against server-side request forgery (SSRF). It resolves the host, keeps only
/// public addresses (plus the ones the operator allows), and connects to those. The check runs on
/// the resolved address at connect time, so DNS rebinding can't get around it.
/// </summary>
public static class NetworkGuard
{
    /// <summary>The setting that lists the private hosts, addresses and networks an operator allows.</summary>
    public const string AllowedPrivateHostsSetting = "Adjutant:Network:AllowedPrivateHosts";

    // NAT64 well-known prefix: the last 4 bytes are an IPv4 address, so judge that address instead.
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");

    private static readonly IPNetwork[] NonPublicNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"), // carrier-grade NAT (Tailscale)
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("192.88.99.0/24"), // deprecated 6to4 relay anycast
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/3"), // multicast and reserved, up to 255.255.255.255
        IPNetwork.Parse("::/96"), // unspecified, loopback and IPv4-compatible
        IPNetwork.Parse("64:ff9b:1::/48"),
        IPNetwork.Parse("100::/64"), // discard-only
        IPNetwork.Parse("2001::/23"), // IETF protocol assignments: Teredo, benchmarking, ORCHID and others
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"), // 6to4
        IPNetwork.Parse("3fff::/20"), // documentation
        IPNetwork.Parse("5f00::/16"), // SRv6 segment identifiers
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("fec0::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    /// <summary>False for loopback, private, link-local, carrier-grade NAT (Tailscale), multicast, reserved and IPv6 transition ranges.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && Nat64.Contains(address))
            return IsPublicAddress(new IPAddress(address.GetAddressBytes().AsSpan(12)));
        return address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6
            && !NonPublicNetworks.Any(network => network.Contains(address));
    }

    /// <summary>
    /// Resolves <paramref name="host"/> and connects a TCP socket to an allowed address.
    /// <paramref name="allowedPrivateHosts"/> holds host names, IP addresses and CIDR networks
    /// that may be private; null means public addresses only, for hosts an untrusted party picks.
    /// <paramref name="timeout"/> bounds the lookup and the connection together; it throws
    /// <see cref="TimeoutException"/> on expiry, and the caller's cancellation still throws
    /// <see cref="OperationCanceledException"/>. Throws <see cref="ProviderOperationException"/> when
    /// no resolved address is allowed. The message goes to the client, so it leaves out the resolved
    /// addresses; <paramref name="logger"/> records them for the operator.
    /// </summary>
    public static async Task<Socket> ConnectAsync(
        string host, int port, IReadOnlyCollection<string>? allowedPrivateHosts, CancellationToken cancellationToken,
        TimeSpan? timeout = null, ILogger? logger = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // CancelAfter(Zero) only arms a timer, so a fast lookup and connect could finish first.
        if (timeout <= TimeSpan.Zero)
            deadline.Cancel();
        else if (timeout is { } limit)
            deadline.CancelAfter(limit);

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, deadline.Token);
            var allowed = addresses.Where(a => IsAllowed(host, a, allowedPrivateHosts)).ToArray();
            if (allowed.Length == 0)
            {
                logger?.LogWarning(
                    "Blocked a connection to {Host}: it resolves only to non-public addresses ({Addresses})",
                    host, string.Join(", ", addresses.Distinct()));
                throw new ProviderOperationException(BlockedMessage(host, canAllow: allowedPrivateHosts is not null));
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, port, deadline.Token);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Connecting to '{host}' timed out.");
        }
    }

    /// <summary>
    /// An HTTP handler that connects only through <see cref="ConnectAsync"/>.
    /// <paramref name="allowedPrivateHosts"/> is read on each new connection, so a changed setting
    /// applies to new connections. Return null from it for URLs an untrusted party picks.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(
        Func<IReadOnlyCollection<string>?> allowedPrivateHosts, ILogger? logger = null) => new()
    {
        // Through a proxy the callback would check the proxy's address, not the target's.
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) => new NetworkStream(
            await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, allowedPrivateHosts(), cancellationToken, logger: logger),
            ownsSocket: true),
    };

    /// <summary>
    /// True for a public address, and for a private one that <paramref name="allowedPrivateHosts"/>
    /// allows by host name, by address or by CIDR network.
    /// </summary>
    internal static bool IsAllowed(string host, IPAddress address, IReadOnlyCollection<string>? allowedPrivateHosts)
    {
        if (IsPublicAddress(address))
            return true;
        if (allowedPrivateHosts is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        foreach (var entry in allowedPrivateHosts)
        {
            var value = entry.Trim();
            if (string.Equals(value, host, StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(value, out var single) && single.Equals(address))
                || (value.Contains('/') && IPNetwork.TryParse(value, out var network) && network.Contains(address)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The client-facing refusal. The setting comes before the host name: error details are capped
    /// in length, and a long host name must not cut the remedy off.
    /// </summary>
    internal static string BlockedMessage(string host, bool canAllow) =>
        canAllow
            ? "Connection blocked: the host resolves to a private or reserved address. " +
              $"To allow it, add the host to {AllowedPrivateHostsSetting}. Host: '{host}'."
            : $"Connection to '{host}' was blocked because it doesn't resolve to a public address.";
}
