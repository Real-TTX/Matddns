using System.Text.RegularExpressions;
using Matddns.Models;
using Matddns.Services;

namespace Matddns.Support;

/// <summary>The words the pages show: the kinds of sources and domain groups, the state of a source and why a record could not be written.</summary>
public static partial class Labels
{
    public static string Source(SourceKind kind) => kind switch
    {
        SourceKind.Unifi => "UniFi",
        SourceKind.UnifiCloud => "UniFi Cloud",
        SourceKind.Static => "Static IP",
        SourceKind.Push => "DynDNS Server",
        SourceKind.Dns => "DNS lookup",
        SourceKind.Fritzbox => "FRITZ!Box",
        SourceKind.Matddns => "Matddns peer",
        _ => "Public IP"
    };

    public static string Domain(DomainKind kind) => kind switch
    {
        DomainKind.NetcupCloud => "Netcup",
        DomainKind.Netcup => "Netcup legacy",
        DomainKind.Cloudflare => "Cloudflare",
        DomainKind.Hetzner => "Hetzner DNS",
        DomainKind.GoDaddy => "GoDaddy",
        DomainKind.Matddns => "Matddns peer",
        _ => "DynDNS"
    };

    /// <summary>The provider of a group; one that is reached by DynDNS has the name of its provider ("DuckDNS") as far as Matddns knows its update URL.</summary>
    public static string Provider(DomainGroup group)
        => (group.Kind == DomainKind.DynDns ? DynDnsPresets.Of(group.DynDns?.UpdateUrl)?.Label : null) ?? Domain(group.Kind);

    /// <summary>
    /// The state of a source: "err" when an entry reports an error or a source without any entry did not answer (<paramref name="attempt"/>), "ok" when an
    /// entry has an address, otherwise "pending". The value of <see cref="Ui.Pill"/>.
    /// </summary>
    public static string State(SourceGroup group, SourceAttempt? attempt)
        => group.Entries.Any(e => e.LastError != null) || NeverAnswered(group, attempt) ? "err"
            : group.Entries.Any(HasAddress) ? "ok"
            : "pending";

    /// <summary>The state of one entry of a source.</summary>
    public static string State(SourceEntry entry) => entry.LastError != null ? "err" : HasAddress(entry) ? "ok" : "pending";

    public static string StateText(string state) => state switch { "err" => "Error", "ok" => "OK", _ => "Pending" };

    /// <summary>A source that was asked in vain and has no entry yet that could carry the error.</summary>
    public static bool NeverAnswered(SourceGroup group, SourceAttempt? attempt) => group.Entries.Count == 0 && attempt?.LastError != null;

    /// <summary>Why a source is in the state "err": the error of its first failing entry (with the name of the entry when there are more), else of the last attempt.</summary>
    public static string? SourceError(SourceGroup group, SourceAttempt? attempt)
        => group.Entries.FirstOrDefault(e => e.LastError != null) is { } entry
            ? (group.Entries.Count > 1 && !string.IsNullOrEmpty(entry.Label) ? $"{entry.Label}: {SourceReason(entry.LastError!)}" : SourceReason(entry.LastError!))
            : NeverAnswered(group, attempt) ? SourceReason(attempt!.LastError!) : null;

    /// <summary>The error of a source in a sentence people understand; one that is not known here stays as it is.</summary>
    public static string SourceReason(string error) => error switch
    {
        "down" => "The connection is down.",
        "no lease" => "The connection has no address.",
        "no IP" or "no public IP" => "It has no public address.",
        "no IP configured" => "No address is entered.",
        "gateway not found" => "This gateway no longer exists.",
        "not on remote" => "The other Matddns no longer has it.",
        _ when error.Contains("key rejected", StringComparison.Ordinal) => "The UniFi cloud refused the key. Use a key of the Site Manager.",
        _ when error.Contains("token rejected", StringComparison.Ordinal) => "The other Matddns refused the token.",
        _ when SourceRefused().IsMatch(error) => "The source refused the username or password.",
        _ when SourceFault().Match(error) is { Success: true } fault => $"The source has a fault (HTTP {fault.Groups[1].Value}).",
        // an answer with a status code did arrive, so the source is there
        _ when SourceSilent().IsMatch(error) && !SourceStatus().IsMatch(error) => "The source does not answer.",
        _ => error,
    };

    private static bool HasAddress(SourceEntry e) => !string.IsNullOrEmpty(e.CurrentIp) || !string.IsNullOrEmpty(e.CurrentIpv6);

    /// <summary>What an entry of a source is called: "Office · WAN 2", or only "Office" when the source has no other entry.</summary>
    public static string SourceName(SourceGroup group, SourceEntry? entry)
        => entry != null && group.Entries.Count > 1 && !string.IsNullOrEmpty(entry.Label) ? $"{group.Name} · {entry.Label}" : group.Name;

    /// <summary>The same for a source as the history keeps it ("Office · Static IP"), while the source still exists.</summary>
    public static string SourceName(string stored, AppConfig config)
        => config.Sources.FirstOrDefault(g => g.Entries.Count == 1 && stored == $"{g.Name} · {g.Entries[0].Label}")?.Name ?? stored;

    /// <summary>Whether a rule failed because of the credentials of its domain group: the page that fixes it is the one of the group.</summary>
    public static bool IsCredentialProblem(Rule rule, AppConfig config) => Explain(rule, config).Credentials;

    /// <summary>Why a rule failed, in a sentence people understand; the words of the provider are <see cref="ProviderAnswer"/>. Never empty.</summary>
    public static string Reason(Rule rule, AppConfig config) => Explain(rule, config).Text;

    /// <summary>What the provider answered to the last failed write, as it is stored ("DynDNS: badauth").</summary>
    public static string ProviderAnswer(Rule rule)
        => rule.LastError ?? (rule.LastResult is { } result ? ResultPrefix().Replace(result, "") : "");

    private static (string Text, bool Credentials) Explain(Rule rule, AppConfig config)
    {
        if (rule.LastResult == "no source") return ("No source has a usable address.", false);
        if (rule.LastResult == "target missing") return ("The record no longer exists.", false);

        var kind = config.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId)?.Kind ?? DomainKind.DynDns;
        var stored = ProviderAnswer(rule).Trim();
        var answer = stored;
        if (answer.StartsWith(Domain(kind) + ":", StringComparison.OrdinalIgnoreCase)) answer = answer[(Domain(kind).Length + 1)..].Trim();
        if (answer.Length == 0) return ("The provider gave no reason.", false);

        switch (answer.Split(' ', 2)[0].ToLowerInvariant())
        {
            case "badauth": return ("The provider refused the username or password.", true);
            case "nohost" or "notfqdn" or "!yours": return ("The provider does not know this record.", false);
            case "abuse": return ("The provider blocked updates for this host.", false);
            case "911" or "dnserr": return ("The provider has a fault. Matddns keeps trying.", false);
        }

        if (kind == DomainKind.Cloudflare && CloudflareTokenError().IsMatch(answer)) return ("Cloudflare refused the API token.", true);
        if (kind == DomainKind.DynDns && RefusedStatus().IsMatch(answer)) return ("The provider refused the username or password.", true);
        if (FaultStatus().IsMatch(answer)) return ("The provider has a fault. Matddns keeps trying.", false);
        if (NamecheapError().Match(answer) is { Success: true } said) return ($"The provider says: {said.Groups[1].Value.Trim()}", false);
        if (answer.StartsWith('<') || answer.Contains("<html", StringComparison.OrdinalIgnoreCase)) return ("The provider answered with an error page.", false);
        return (stored, CredentialWords().IsMatch(answer));
    }

    // the UniFi client names the answer of each way it tried: "UniFi-OS /api/auth/login: 401 Unauthorized (…)"
    [GeneratedRegex(@": 40[13] ")]
    private static partial Regex SourceRefused();

    [GeneratedRegex(@"does not indicate success: (5\d\d)")]
    private static partial Regex SourceFault();

    [GeneratedRegex(@": \d{3} ")]
    private static partial Regex SourceStatus();

    [GeneratedRegex("no response|No route to host|Connection refused|timed out|HttpClient\\.Timeout|Name or service not known|No such host", RegexOptions.IgnoreCase)]
    private static partial Regex SourceSilent();

    [GeneratedRegex("^(err|error): ", RegexOptions.IgnoreCase)]
    private static partial Regex ResultPrefix();

    // 6003 invalid request headers (a token that is no token), 9109 invalid access token, 10000 authentication error
    [GeneratedRegex(@"\((6003|9109|10000)\)")]
    private static partial Regex CloudflareTokenError();

    [GeneratedRegex(@"^HTTP 40[13]\b")]
    private static partial Regex RefusedStatus();

    [GeneratedRegex(@"^HTTP 5\d\d\b")]
    private static partial Regex FaultStatus();

    // Namecheap answers with XML that names the reason
    [GeneratedRegex("<Err1>([^<]+)</Err1>", RegexOptions.IgnoreCase)]
    private static partial Regex NamecheapError();

    // what the clients of the other providers say about a key, a token or a sign-in: "API token missing", "unauthorized", "UNABLE_TO_AUTHENTICATE"
    [GeneratedRegex(@"\bmissing$|API token|unauthorized|authenticat|^HTTP 40[13]\b", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialWords();

    /// <summary>The name of the system that owns an object (its <c>managedBy</c> value, set through the management API): "mattiverse" reads "Mattiverse".</summary>
    public static string ManagedBy(string managedBy)
        => managedBy.Equals("mattiverse", StringComparison.OrdinalIgnoreCase) ? "Mattiverse" : managedBy;
}
