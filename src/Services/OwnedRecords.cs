using Matddns.Models;

namespace Matddns.Services;

/// <summary>
/// The records Matddns created at a provider itself (Netcup legacy: <see cref="DomainEntry.ProviderRecordId"/> with <see cref="DomainEntry.CreatedByMatddns"/>).
/// <see cref="ConfigService"/> takes them before every change of the configuration (the pages, the APIs, an import) and compares them after it: an entry
/// that left its group (removed, its type, name or zone changed, the group deleted) hands its record to <see cref="AppConfig.PendingDeletes"/>, which the
/// updater deletes at the provider. A record Matddns did not create is never in here, so it is never deleted.
/// An entry that is gone (removed, the group deleted) may only be away for a moment (a caller that sends the list while an app is restored):
/// its record is deleted after <see cref="Grace"/>, and an entry that wants it again in that time takes it back. An entry that is still there
/// but wants another record (its type, name or zone changed) lets the old one go in the next pass.
/// </summary>
internal static class OwnedRecords
{
    /// <summary>How long the record of an entry that is gone waits before it is deleted at the provider.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    /// <summary>A created record as it was before a change, with the account of its group (to delete it after the group is gone).</summary>
    internal sealed record Owned(string GroupId, string GroupName, NetcupSettings Account, string EntryId, string Hostname, DnsRecordType Type, string Zone, string Host, string RecordId);

    public static List<Owned> Of(AppConfig c) =>
        c.Domains
            .Where(g => g.Kind == DomainKind.Netcup && g.Netcup != null)
            .SelectMany(g => g.Entries
                .Where(e => e.CreatedByMatddns && !string.IsNullOrEmpty(e.ProviderRecordId))
                .Select(e =>
                {
                    var (zone, host) = RecordWriter.ZoneAndHost(e);
                    return new Owned(g.Id, g.Name, Copy(g.Netcup!), e.Id, e.Hostname, e.Type, zone, host, e.ProviderRecordId!);
                }))
            .ToList();

    private static NetcupSettings Copy(NetcupSettings s) =>
        new() { CustomerNumber = s.CustomerNumber, ApiKey = s.ApiKey, ApiPassword = s.ApiPassword, AllowDynamic = s.AllowDynamic };

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Queues the records of <paramref name="before"/> whose entry left its group in <paramref name="after"/>; returns how many.</summary>
    public static int TrackLeft(List<Owned> before, AppConfig after)
    {
        var queued = 0;
        foreach (var o in before)
        {
            var group = after.Domains.FirstOrDefault(g => g.Id == o.GroupId && g.Kind == DomainKind.Netcup);
            var entry = group?.Entries.FirstOrDefault(e => e.Id == o.EntryId);
            if (entry != null)
            {
                var (zone, host) = RecordWriter.ZoneAndHost(entry);
                var same = entry.Type == o.Type && Same(zone, o.Zone) && Same(host, o.Host);
                if (entry.ProviderRecordId != null && entry.ProviderRecordId != o.RecordId) continue; // the updater made it anew (the old one was gone)
                if (same)
                {
                    // still the same record (an import of an older copy may have lost the mark: it is kept)
                    entry.ProviderRecordId = o.RecordId;
                    entry.CreatedByMatddns = true;
                    continue;
                }
                // its type, name or zone changed: the old record goes (in the next pass), a new one is made for the entry
                entry.ProviderRecordId = null;
                entry.CreatedByMatddns = false;
            }
            if (Queue(after, o, away: entry == null)) queued++;
        }
        return queued;
    }

    /// <summary>Adds the record to the deletes (once): due after <see cref="Grace"/> when its entry is <paramref name="away"/>, else in the next pass.</summary>
    public static bool Queue(AppConfig c, Owned o, bool away)
    {
        var now = DateTime.UtcNow;
        if (c.PendingDeletes.Any(p => p.RecordId == o.RecordId && Same(p.Zone, o.Zone))) return false;
        c.PendingDeletes.Add(new PendingRecordDelete
        {
            Kind = DomainKind.Netcup,
            GroupId = o.GroupId,
            GroupName = o.GroupName,
            Hostname = o.Hostname,
            Zone = o.Zone,
            Host = o.Host,
            Type = o.Type,
            RecordId = o.RecordId,
            Netcup = o.Account,
            Since = now,
            NextTry = away ? now + Grace : null,
        });
        return true;
    }
}
