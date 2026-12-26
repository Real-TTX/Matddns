namespace Matddns.Support;

/// <summary>
/// The values a router needs to report its address to a DynDNS Server source (<c>_RouterSetup.cshtml</c>). The names in angle brackets and with a percent sign are
/// placeholders the router fills in itself. With <paramref name="Namespace"/> (a dynamic rule uses the source) the router also names its record.
/// </summary>
/// <param name="BaseUrl">The address of Matddns as the browser reached it.</param>
/// <param name="Token">The token of the source.</param>
/// <param name="Namespace">Below which name a dynamic rule keeps records ("dyn.example.org"), else null.</param>
/// <param name="OpenedLocally">Matddns was opened as localhost, an address no router can use.</param>
public sealed record RouterSetup(string BaseUrl, string Token, string? Namespace, bool OpenedLocally)
{
    private string Host => BaseUrl[(BaseUrl.IndexOf("://", StringComparison.Ordinal) + 3)..];

    public string UpdateUrl => Namespace != null
        ? $"{BaseUrl}/update?token={Token}&hostname=<name>.{Namespace}&myip=%i"
        : $"{BaseUrl}/api/update?token={Token}&ipv4=<your-ipv4>&ipv6=<your-ipv6>";

    public string FritzUrl => Namespace != null
        ? $"{BaseUrl}/nic/update?token={Token}&hostname=<domain>&ipv4=<ipaddr>&ipv6=<ip6addr>"
        : $"{BaseUrl}/nic/update?token={Token}&ipv4=<ipaddr>&ipv6=<ip6addr>";

    /// <summary>Without the scheme: the client of UniFi takes it for a host name otherwise and never sends.</summary>
    public string UnifiServer => Namespace != null
        ? $"{Host}/update?token=%p&hostname=%h&ipv4=%i"
        : $"{Host}/update?token=%p&ipv4=%i";

    /// <summary>The name of the router: the record it keeps with a dynamic rule, else only a label.</summary>
    public string Hostname => Namespace != null ? $"<name>.{Namespace}" : "wan.example.com";
}
