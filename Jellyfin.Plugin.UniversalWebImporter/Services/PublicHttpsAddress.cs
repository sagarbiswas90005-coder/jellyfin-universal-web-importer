using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>Validation and pinned connection support for public HTTPS destinations only.</summary>
public static class PublicHttpsAddress
{
    public static async Task<Uri> ValidateAsync(string value, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("Enter a valid HTTPS URL without embedded credentials.");
        }

        await ResolvePublicAddressesAsync(uri.DnsSafeHost, cancellationToken).ConfigureAwait(false);
        return uri;
    }

    /// <summary>
    /// Socket callback for SocketsHttpHandler. Uses the checked address list directly, avoiding a second DNS lookup
    /// between URL validation and the outbound connection.
    /// </summary>
    public static async ValueTask<Stream> ConnectPublicAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = await ResolvePublicAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                lastError = exception;
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Unable to connect to a validated public HTTPS address.", lastError);
    }

    private static async Task<IPAddress[]> ResolvePublicAddressesAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                throw new ArgumentException("The website host could not be resolved.", exception);
            }
        }

        if (addresses.Length == 0 || addresses.Any(IsNonPublic))
        {
            throw new ArgumentException("The website must resolve only to globally routable public IP addresses.");
        }

        return addresses;
    }

    private static bool IsNonPublic(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) return IsNonPublic(ip.MapToIPv4());

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 0 ||
                   bytes[0] == 10 ||
                   bytes[0] == 127 ||
                   bytes[0] == 169 && bytes[1] == 254 ||
                   bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                   bytes[0] == 192 && bytes[1] == 168 ||
                   bytes[0] == 100 && bytes[1] is >= 64 and <= 127 ||
                   bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2 ||
                   bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99 ||
                   bytes[0] == 198 && bytes[1] is 18 or 19 ||
                   bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100 ||
                   bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113 ||
                   bytes[0] >= 224;
        }

        // Permit IPv6 global-unicast space (2000::/3) only; reject unspecified, loopback, link-local,
        // unique-local, multicast and documentation ranges.
        if ((bytes[0] & 0xE0) != 0x20) return true;
        // Reject documentation, 6to4, and the IETF special-purpose 2001::/23 block.
        return bytes[0] == 0x20 && bytes[1] == 0x01 &&
                   (bytes[2] == 0x00 || bytes[2] == 0x0D) ||
               bytes[0] == 0x20 && bytes[1] == 0x02 ||
               bytes[0] == 0x3F && bytes[1] == 0xFF;
    }
}
