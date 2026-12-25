using System.Net;
using System.Net.Sockets;
using Kiitou.Hosts;

namespace Kiitou.Network;

/// <summary>
/// Asks Windows' own resolver, the one programs use, which answers from the hosts file and the DNS
/// cache before asking a DNS server. Unlike <see cref="IDnsResolver"/>, which bypasses both on
/// purpose to see what public DNS publishes.
/// </summary>
public interface ISystemResolver
{
    /// <summary>
    /// The addresses Windows returns for <paramref name="hostname"/> in one address family, in the
    /// order it gave them, normalised. Empty when Windows answers with no address. Throws when the
    /// lookup itself fails.
    /// </summary>
    Task<IReadOnlyList<string>> ResolveAsync(string hostname, IpFamily family, CancellationToken cancellationToken);
}

public sealed class SystemResolver : ISystemResolver
{
    public async Task<IReadOnlyList<string>> ResolveAsync(string hostname, IpFamily family, CancellationToken cancellationToken)
    {
        AddressFamily wanted = family == IpFamily.IPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        try
        {
            IPAddress[] addresses = await System.Net.Dns.GetHostAddressesAsync(hostname, wanted, cancellationToken).ConfigureAwait(false);
            return addresses
                .Where(a => a.AddressFamily == wanted)
                .Select(a => IpAddressRules.TryNormalize(a.ToString(), out string normalized, out _, out _) ? normalized : a.ToString())
                .ToList();
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            // Windows answered: there is no address for this name in this family.
            return [];
        }
    }
}
