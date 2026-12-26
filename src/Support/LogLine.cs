using System.Text.RegularExpressions;
using Matddns.Models;
using Matddns.Services;

namespace Matddns.Support;

/// <summary>
/// A log entry as people read it: who wrote it ("Rule · www.example.dev", "Source · Office") with the page it belongs to, and the message without the
/// index of the source. The entry itself, in the file and in memory, stays as it is.
/// </summary>
public sealed partial record LogLine(string Sender, string? Href, string Message)
{
    public static LogLine Of(LogEntry entry, AppConfig config)
    {
        var (sender, href) = SenderOf(entry.Source, config);
        return new LogLine(sender, href, SourceIndex().Replace(entry.Message, ""));
    }

    private static (string Sender, string? Href) SenderOf(string source, AppConfig config)
    {
        var parts = source.Split(':', 2);
        if (parts.Length < 2) return (source, null);
        var name = parts[1];

        switch (parts[0])
        {
            case "src":
                var group = config.Sources.FirstOrDefault(s => s.Name == name);
                return ($"Source · {name}", group == null ? null : $"/Sources/Edit?id={group.Id}");
            case "rule": // "A home.example.com"
                var target = name.Split(' ', 2);
                if (target.Length < 2) return ($"Rule · {name}", null);
                var records = config.Domains.SelectMany(d => d.Entries)
                    .Where(e => e.Type.ToString() == target[0] && e.Hostname.Equals(target[1], StringComparison.OrdinalIgnoreCase)).Select(e => e.Id).ToHashSet();
                var rule = config.Rules.FirstOrDefault(r => !r.Dynamic && records.Contains(r.DomainEntryId));
                return ($"Rule · {target[1]}", rule == null ? null : $"/Rules/Edit?id={rule.Id}");
            case "netcup":
                return ($"Netcup · {name}", null);
            default:
                return (source, null);
        }
    }

    [GeneratedRegex(@" \(src#-?\d+\)")]
    private static partial Regex SourceIndex();
}
