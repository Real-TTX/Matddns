namespace Matddns.Models;

public class AppConfig
{
    public int SchemaVersion { get; set; }                   // config schema version; migrated up on load (see ConfigService)
    public AuthSection Auth { get; set; } = new();           // legacy single account; migrated into Users on load
    public List<UserAccount> Users { get; set; } = new();
    public AppSettings Settings { get; set; } = new();
    public List<SourceGroup> Sources { get; set; } = new();
    public List<DomainGroup> Domains { get; set; } = new();
    public List<Rule> Rules { get; set; } = new();

    /// <summary>
    /// Records Matddns created at a provider whose entry left its group (removed, its type changed, the group deleted): the updater deletes them
    /// at the provider and drops them here (see <c>OwnedRecords</c>). Never one Matddns did not create.
    /// </summary>
    public List<PendingRecordDelete> PendingDeletes { get; set; } = new();

    /// <summary>
    /// Removes source entries from the failover lists of the rules together with their CNAME targets, which belong to the same position: the target of a
    /// later source must not slide onto the one before it. Used by the pages and the management API when a source or an entry is deleted.
    /// </summary>
    public void DropSourceEntries(ICollection<string> entryIds)
    {
        if (entryIds.Count == 0) return;
        foreach (var r in Rules)
            for (var i = r.SourceEntryIdsInOrder.Count - 1; i >= 0; i--)
                if (entryIds.Contains(r.SourceEntryIdsInOrder[i]))
                {
                    r.SourceEntryIdsInOrder.RemoveAt(i);
                    if (i < r.CnameTargets.Count) r.CnameTargets.RemoveAt(i);
                }
    }
}

/// <summary>A record Matddns created at the provider and has to delete there, with what it needs to do so after its group is gone.</summary>
public class PendingRecordDelete
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DomainKind Kind { get; set; } = DomainKind.Netcup;
    public string GroupId { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Hostname { get; set; } = "";   // the FQDN, for the log
    public string Zone { get; set; } = "";
    public string Host { get; set; } = "";       // the record name in the zone (@, www, home)
    public DnsRecordType Type { get; set; } = DnsRecordType.A;
    public string RecordId { get; set; } = "";   // the provider's id of the record
    public NetcupSettings? Netcup { get; set; }  // the credentials of the group when the entry left it (used once the group is gone)
    public DateTime Since { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    public DateTime? NextTry { get; set; }       // not before (an entry that is gone: an hour after it left, then the back-off); null = the next pass
    public string? LastError { get; set; }
}

public class UserAccount
{
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = ""; // empty for an account MatIdentity created: no local sign-in until a password is set

    /// <summary>The claim <c>sub</c> of the person in MatIdentity this account is linked with; null = not linked (then not written to config.json).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalSubject { get; set; }

    /// <summary>
    /// When MatIdentity signed the person out everywhere (back-channel logout with <c>sub</c> alone): every session of this account that started
    /// before is ended. Null = never (then not written to config.json).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SignedOutAt { get; set; }

    /// <summary>
    /// The sessions of MatIdentity (claim <c>sid</c>) that MatIdentity ended (back-channel logout with a <c>sid</c>): a session of this account that
    /// started with one of them is ended. Kept as long as a session cookie can live; null = none (then not written to config.json).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<EndedSession>? EndedSessions { get; set; }
}

/// <summary>A session of MatIdentity (its <c>sid</c>) that was ended at <see cref="At"/>.</summary>
public class EndedSession
{
    public string Sid { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

public class AppSettings
{
    // fully qualified because LogLevel lives in Matddns.Services (conflict with Microsoft.Extensions.Logging.LogLevel)
    public Matddns.Services.LogLevel MinLogLevel { get; set; } = Matddns.Services.LogLevel.Info;
    public int LogRetentionDays { get; set; } = 14; // 0 = unlimited
    public string TimeZone { get; set; } = ""; // IANA id (e.g. Europe/Berlin); empty = UTC. Applies to UI times except the log.
    public bool AnonymousDashboard { get; set; } = false; // show the dashboard (read-only) without a login
    public NotificationSettings Notifications { get; set; } = new();

    /// <summary>Write the application log (<c>/data/log.txt</c>). Off: nothing is written, kept or streamed (the existing file stays until it is cleared).</summary>
    public bool LogEnabled { get; set; } = true;

    /// <summary>Stream what happens to the signed-in pages: new log entries on the Log page, a changed state on the dashboard. Off: nothing is streamed.</summary>
    public bool LiveLogEnabled { get; set; } = true;

    /// <summary>Keep the history of IP changes (<c>/data/history.jsonl</c>). Off: no change is written (notifications still work).</summary>
    public bool HistoryEnabled { get; set; } = true;

    public RegionBlockSettings RegionBlock { get; set; } = new();
}

/// <summary>
/// Which countries may reach Matddns, by the country database of <c>GeoIpService</c> (DB-IP Lite). Fail closed: while it is on and the database cannot be read, every
/// guarded request from a public address is refused. Addresses of the own networks (private, loopback, link-local, CGNAT, ULA) are never guarded.
/// </summary>
public class RegionBlockSettings
{
    public bool Enabled { get; set; }

    /// <summary>Allow: only the <see cref="Countries"/> may come in. Block: every country but those.</summary>
    public RegionMode Mode { get; set; } = RegionMode.Allow;

    /// <summary>ISO 3166-1 alpha-2 codes, upper case (<c>DE</c>, <c>AT</c>).</summary>
    public List<string> Countries { get; set; } = new();

    /// <summary>Guard the DynDNS receiver and the peer pull (<c>/api/update</c>, <c>/nic/update</c>, <c>/update</c>, <c>/api/source</c>).</summary>
    public bool Updates { get; set; } = true;

    /// <summary>Guard the web pages and the sign-in.</summary>
    public bool Pages { get; set; }

    /// <summary>Guard the other APIs (monitoring, platform contract, management API).</summary>
    public bool Apis { get; set; }
}

public enum RegionMode { Allow, Block }

public class AuthSection
{
    public string Username { get; set; } = "admin";
    public string PasswordHash { get; set; } = "";
}

/// <summary>Who is told when a record gets a new IP or cannot be updated, and how.</summary>
public class NotificationSettings
{
    public bool OnChange { get; set; } = true;     // a record was written with a new value
    public bool OnFailure { get; set; } = true;    // a record cannot be updated (once, at the first failure) and when it works again
    public bool OnSource { get; set; } = true;     // a source entry (a WAN, a router, a peer) fails (once) and when it works again
    public MailSettings Mail { get; set; } = new();
    public WebhookSettings Webhook { get; set; } = new();
}

/// <summary>
/// Mail over SMTP. The fields are those of the <c>MATSMTP_*</c> variables of the Mat platform (host, port, username, password, from,
/// TLS none / starttls / tls), so mail through MatSMTP can replace them one to one (see <c>NotificationService.EffectiveMail</c>).
/// </summary>
public class MailSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public MailTls Tls { get; set; } = MailTls.StartTls;
    public string To { get; set; } = "";           // one or more addresses, separated by commas
}

/// <summary>How the SMTP connection is secured, as <c>MATSMTP_TLS</c> names it: none, starttls, tls (TLS from the first byte).</summary>
public enum MailTls { None, StartTls, Tls }

public class WebhookSettings
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = "";          // may carry a token (Gotify ?token=), so it is treated as a secret
    public WebhookFormat Format { get; set; } = WebhookFormat.Json;
}

/// <summary>Json: a JSON object for any receiver. Ntfy: plain text with a Title header (ntfy.sh topic URL). Gotify: its message JSON (URL with ?token=).</summary>
public enum WebhookFormat { Json, Ntfy, Gotify }
