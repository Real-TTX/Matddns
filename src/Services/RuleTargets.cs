using System.Text.Json;
using Matddns.Models;

namespace Matddns.Services;

/// <summary>
/// What a rule writes to: its domain group (kind and account) and its record (name, zone, type). <see cref="ConfigService"/> takes them before every
/// change of the configuration and compares them after it: a rule whose target changed (another record, the record renamed, the group's account
/// changed) loses its last result, so it writes again instead of taking the value it wrote to the old target for done.
/// </summary>
internal static class RuleTargets
{
    private static readonly JsonSerializerOptions Json = new();

    public static Dictionary<string, string> Of(AppConfig c)
    {
        var accounts = new Dictionary<string, string>(); // each group's account once, not once per rule
        var targets = new Dictionary<string, string>();
        foreach (var r in c.Rules.Where(r => !r.Dynamic)) targets[r.Id] = Fingerprint(r, c, accounts);
        return targets;
    }

    /// <summary>The target of <paramref name="rule"/> in <paramref name="c"/> as one string (only kept in memory: it holds the group's account).</summary>
    public static string Fingerprint(Rule rule, AppConfig c, Dictionary<string, string>? accounts = null)
    {
        var g = c.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId);
        var e = g?.Entries.FirstOrDefault(x => x.Id == rule.DomainEntryId);
        if (g == null || e == null) return $"{rule.DomainGroupId}|{rule.DomainEntryId}|missing";
        var (zone, host) = g.IsZoneBased ? RecordWriter.ZoneAndHost(e) : ("", "");
        if (accounts == null || !accounts.TryGetValue(g.Id, out var account))
        {
            account = Account(g);
            if (accounts != null) accounts[g.Id] = account;
        }
        return string.Join('\n', g.Id, e.Id, g.Kind, account, e.Type, e.Hostname.ToLowerInvariant(), zone.ToLowerInvariant(), host.ToLowerInvariant());
    }

    private static string Account(DomainGroup g) => g.Kind switch
    {
        DomainKind.DynDns => JsonSerializer.Serialize(g.DynDns, Json),
        DomainKind.Netcup => JsonSerializer.Serialize(g.Netcup, Json),
        DomainKind.NetcupCloud => JsonSerializer.Serialize(g.NetcupCloud, Json),
        DomainKind.Cloudflare => JsonSerializer.Serialize(g.Cloudflare, Json),
        DomainKind.Hetzner => JsonSerializer.Serialize(g.Hetzner, Json),
        DomainKind.GoDaddy => JsonSerializer.Serialize(g.GoDaddy, Json),
        DomainKind.Matddns => JsonSerializer.Serialize(g.Matddns, Json),
        _ => "",
    };

    /// <summary>Resets the last result of every rule of <paramref name="after"/> whose target is not the one of <paramref name="before"/>; returns how many.</summary>
    public static int ResetChanged(Dictionary<string, string> before, AppConfig after)
    {
        var reset = 0;
        var accounts = new Dictionary<string, string>();
        foreach (var r in after.Rules.Where(r => !r.Dynamic))
        {
            if (!before.TryGetValue(r.Id, out var was) || was == Fingerprint(r, after, accounts)) continue;
            r.LastRun = null; // due in the next pass
            r.LastResult = null;
            r.LastError = null;
            r.LastSourceSignature = null;
            r.FailCount = 0;
            reset++;
        }
        return reset;
    }
}
