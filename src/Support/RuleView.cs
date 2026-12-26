using System.Globalization;
using Matddns.Models;
using Matddns.Services;

namespace Matddns.Support;

/// <summary>
/// What the pages say about a rule: its record, its state, the address the record has, the source it comes from and, when it fails, why. One place for the
/// dashboard, the list and the pages of the rules and records, so the same rule is never told in two ways.
/// </summary>
public sealed record RuleView
{
    public required Rule Rule { get; init; }

    /// <summary>The full name of the record, or the namespace of a dynamic rule ("*.dyn.example.org").</summary>
    public required string Name { get; init; }

    /// <summary>A, AAAA or CNAME; "dynamic" for a dynamic rule.</summary>
    public required string Type { get; init; }

    /// <summary>"ok", "failover" (a source below the first one is used), "err", "pending" or "disabled": the value of <see cref="Ui.Pill"/>.</summary>
    public required string State { get; init; }

    /// <summary>Why it fails, or what keeps a dynamic rule from creating records; else null.</summary>
    public string? Reason { get; init; }

    /// <summary>The domain group whose credentials the provider refused: the page where it is fixed.</summary>
    public DomainGroup? FixGroup { get; init; }

    /// <summary>The address the record has: the last value that was written.</summary>
    public string? Address { get; init; }

    /// <summary>The address a failing record should have.</summary>
    public string? Wanted { get; init; }

    /// <summary>The source in use (before the first run the first one).</summary>
    public string? Source { get; init; }

    /// <summary>The other sources in one short line: "Fallback: LTE backup", "+2 fallbacks", "Instead of Home fibre".</summary>
    public string? OtherSources { get; init; }

    /// <summary>When the rule was last evaluated, or a dynamic receiver last heard from.</summary>
    public DateTime? LastCheck { get; init; }

    /// <summary>When a failing write is tried again.</summary>
    public DateTime? NextTry { get; init; }

    public string Href => (Rule.Dynamic ? "/Rules/Dynamic?id=" : "/Rules/Edit?id=") + Rule.Id;

    /// <summary>"home.example.com (A)", or the namespace of a dynamic rule.</summary>
    public string FullName => Rule.Dynamic ? Name : $"{Name} ({Type})";

    public string StateText => TextOf(State);

    /// <summary>What needs a look comes first: errors, then rules that never ran, failover, in sync, disabled.</summary>
    public int Rank => State switch { "err" => 0, "pending" => 1, "failover" => 2, "ok" => 3, _ => 4 };

    /// <summary>The states in the order of <see cref="Rank"/>, with the words of the lists and their filters.</summary>
    public static IReadOnlyList<string> States { get; } = ["err", "pending", "failover", "ok", "disabled"];

    public static string TextOf(string state) => state switch
    {
        "err" => "Error",
        "pending" => "Pending",
        "failover" => "Failover",
        "ok" => "In sync",
        _ => "Disabled",
    };

    /// <summary>Every rule as the lists show it: by state, then by name.</summary>
    public static IReadOnlyList<RuleView> All(AppConfig config, HistoryService history)
        => config.Rules.Select(r => Of(r, config, history)).OrderBy(v => v.Rank).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.Type).ToList();

    public static RuleView Of(Rule rule, AppConfig config, HistoryService history)
        => rule.Dynamic ? OfDynamic(rule, config, history) : OfRecord(rule, config, history);

    /// <summary>What a rule is called: "home.example.com (A)", or the namespace of a dynamic rule.</summary>
    public static string NameOf(Rule rule, AppConfig config)
        => rule.Dynamic ? "*." + rule.DynamicBaseFqdn
            : EntryOf(rule, config)?.Display ?? "Deleted record";

    /// <summary>The record a rule keeps, or null when it no longer exists (and for a dynamic rule).</summary>
    public static DomainEntry? EntryOf(Rule rule, AppConfig config)
        => config.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId)?.Entries.FirstOrDefault(e => e.Id == rule.DomainEntryId);

    /// <summary>The rule of a record, or null when it has none (of several, which only the management API can make, the one that needs a look).</summary>
    public static RuleView? OfEntry(DomainEntry entry, AppConfig config, HistoryService history)
        => config.Rules.Where(r => !r.Dynamic && r.DomainEntryId == entry.Id).Select(r => Of(r, config, history)).MinBy(v => v.Rank);

    private static RuleView OfRecord(Rule rule, AppConfig config, HistoryService history)
    {
        var group = config.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId);
        var entry = EntryOf(rule, config);
        var type = (entry?.Type ?? DnsRecordType.A).ToString();
        var sources = rule.SourceEntryIdsInOrder;
        var used = sources.IndexOf(rule.LastUsedSourceId ?? "");
        var written = Starts(rule.LastResult, "ok");
        var refused = Starts(rule.LastResult, "err");
        var state = !rule.Enabled ? "disabled"
            : refused || rule.LastResult is "no source" or "target missing" ? "err"
            : !written ? "pending"
            : used > 0 ? "failover" : "ok";
        var address = written ? rule.LastValue : entry == null ? null : history.Of(entry.Hostname, type, 1).FirstOrDefault()?.Value;
        var others = sources.Where((_, i) => i != Math.Max(used, 0)).Select(id => SourceName(id, config)).ToList();

        return new RuleView
        {
            Rule = rule,
            Name = entry?.Hostname ?? "Deleted record",
            Type = type,
            State = state,
            Reason = state == "err" ? Labels.Reason(rule, config) : null,
            FixGroup = state == "err" && Labels.IsCredentialProblem(rule, config) ? group : null,
            Address = address,
            Wanted = state == "err" && refused && rule.LastValue != address ? rule.LastValue : null,
            Source = sources.Count == 0 ? null : SourceName(sources[Math.Max(used, 0)], config),
            OtherSources = state == "failover" ? $"Instead of {SourceName(sources[0], config)}"
                : others.Count switch { 0 => null, 1 => $"Fallback: {others[0]}", var n => string.Create(CultureInfo.InvariantCulture, $"+{n} fallbacks") },
            LastCheck = rule.LastRun,
            NextTry = state == "err" && rule.FailCount > 0 ? rule.LastRun + UpdaterService.RetryDelay(rule.FailCount) : null,
        };
    }

    // A dynamic rule has no result of its own: its receiver writes a record when a device reports. It works once one was written.
    private static RuleView OfDynamic(Rule rule, AppConfig config, HistoryService history)
    {
        var source = config.Sources.FirstOrDefault(s => s.Id == rule.DynamicSourceId);
        var group = config.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId);
        var written = history.OfRule(rule.Id, 1).Count > 0;
        var closed = group != null && !RecordWriter.AllowsCreate(group);
        var state = !rule.Enabled ? "disabled"
            : source == null || group == null || (closed && !written) ? "err"
            : written ? "ok" : "pending";

        return new RuleView
        {
            Rule = rule,
            Name = "*." + rule.DynamicBaseFqdn,
            Type = "dynamic",
            State = state,
            Reason = !rule.Enabled ? null
                : source == null ? "The source of this rule no longer exists."
                : group == null ? "The domain group of this rule no longer exists."
                : closed ? $"New records are switched off for {group.Name}." : null,
            FixGroup = closed ? group : null,
            Source = source?.Name,
            LastCheck = source?.Entries.Max(e => e.LastChecked),
        };
    }

    private static string SourceName(string entryId, AppConfig config)
    {
        var group = config.Sources.FirstOrDefault(s => s.Entries.Any(e => e.Id == entryId));
        return group == null ? "Deleted source" : Labels.SourceName(group, group.Entries.First(e => e.Id == entryId));
    }

    private static bool Starts(string? result, string word) => result?.StartsWith(word, StringComparison.OrdinalIgnoreCase) == true;
}
