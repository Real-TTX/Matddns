using System.Net;
using System.Net.Sockets;

namespace Matddns.Services;

/// <summary>Who a caller is for the rate limits.</summary>
public static class ClientAddress
{
    /// <summary>
    /// The partition of a rate limit: an IPv4 address, or the /64 network of an IPv6 address. One host usually owns a whole /64 and can send from any address
    /// in it, so counting single IPv6 addresses would let it step around every limit (the sign-in, wrong keys, the DynDNS receiver).
    /// </summary>
    public static string KeyOf(IPAddress? address)
    {
        if (address == null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public static string KeyOf(HttpContext http) => KeyOf(http.Connection.RemoteIpAddress);
}
