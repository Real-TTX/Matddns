using System.Net;
using System.Net.Sockets;

namespace Matddns.Services;

/// <summary>Checks shared by the forms and the management API for the addresses Matddns calls and the names it writes.</summary>
public static class InputCheck
{
    /// <summary>
    /// An absolute http(s) URL. Matddns only ever calls such addresses (no file:, ftp: or other schemes); private addresses stay
    /// allowed on purpose, because a FRITZ!Box, a UniFi console or a peer are usually on the local network.
    /// </summary>
    public static bool IsHttpUrl(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var u)
           && u.Scheme is "http" or "https"
           && !string.IsNullOrEmpty(u.Host);

    /// <summary>
    /// An address of <paramref name="family"/> written out in full: <see cref="IPAddress"/> alone would read "1.2.3" as 1.2.0.3 and "5" as 0.0.0.5.
    /// </summary>
    public static bool IsIp(string value, AddressFamily family)
        => (family == AddressFamily.InterNetwork ? value.Count(ch => ch == '.') == 3 : value.Contains(':'))
           && IPAddress.TryParse(value, out var ip) && ip.AddressFamily == family;

    /// <summary>A DNS name such as <c>home.example.com</c> (letters, digits, '-', '_'; a trailing dot is ignored).</summary>
    public static bool IsHostname(string? value)
        => !string.IsNullOrWhiteSpace(value) && PushReceiver.IsValidHostname(value.Trim().TrimEnd('.').ToLowerInvariant());

    /// <summary>The name of a record: a <see cref="IsHostname">DNS name</see>, or one whose first label is the wildcard <c>*</c> (<c>*.example.com</c>).</summary>
    public static bool IsRecordName(string? value)
    {
        var name = (value ?? "").Trim().TrimEnd('.');
        return name.StartsWith("*.", StringComparison.Ordinal) ? IsHostname(name[2..]) : IsHostname(name);
    }

    /// <summary>
    /// The full name of the record <paramref name="record"/> in <paramref name="zone"/>: the zone itself for <c>@</c> or nothing, <c>*.zone</c> for the wildcard
    /// (never the zone: a provider that is given the full name, Cloudflare, would write the apex), otherwise <c>record.zone</c>.
    /// </summary>
    public static string RecordFqdn(string? record, string zone)
        => string.IsNullOrWhiteSpace(record) || record == "@" ? zone : $"{record}.{zone}";
}
