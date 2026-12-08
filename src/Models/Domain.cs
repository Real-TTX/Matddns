namespace Matddns.Models;

public enum DomainKind
{
    DynDns,
    Netcup,       // legacy CCP API (ccp.netcup.net; customer number + API key + API password) - shown as "Netcup legacy"
    Cloudflare,
    Hetzner,
    GoDaddy,
    Matddns,
    NetcupCloud   // new CloudDNS REST API (api.netcup.com/v1; single Bearer key) - shown as "Netcup"
}

public enum DnsRecordType
{
    A,
    AAAA,
    CNAME
}

public class DomainGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public DomainKind Kind { get; set; } = DomainKind.DynDns;
    public DynDnsSettings? DynDns { get; set; }
    public NetcupSettings? Netcup { get; set; }
    public NetcupCloudSettings? NetcupCloud { get; set; }
    public CloudflareSettings? Cloudflare { get; set; }
    public HetznerSettings? Hetzner { get; set; }
    public GoDaddySettings? GoDaddy { get; set; }
    public MatddnsLinkSettings? Matddns { get; set; }   // push to another Matddns instance (its JSON API)
    public List<DomainEntry> Entries { get; set; } = new();

    /// <summary>
    /// What Matddns read of the zones of this group at the provider (Netcup legacy: the TTL of the zone, <c>infoDnsZone</c>, at most once an hour).
    /// Shown, never changed at the provider. Null = nothing read yet (then not written to config.json).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ZoneInfo>? Zones { get; set; }

    /// <summary>Who owns this object (e.g. "mattiverse", set through the management API); null = created by hand. Shown as a badge in the UI.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ManagedBy { get; set; }

    /// <summary>Zone-based API providers use a record-name + zone (like Netcup); DynDNS just uses the full FQDN.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsZoneBased => Kind is DomainKind.Netcup or DomainKind.NetcupCloud or DomainKind.Cloudflare or DomainKind.Hetzner or DomainKind.GoDaddy;
}

/// <summary>A zone of a domain group as the provider describes it: its TTL in seconds and when it was read.</summary>
public class ZoneInfo
{
    public string Name { get; set; } = "";
    public int? Ttl { get; set; }
    public DateTime? ReadAt { get; set; }
}

public class CloudflareSettings
{
    public string ApiToken { get; set; } = "";   // Cloudflare API Token with Zone.DNS edit (Bearer)

    /// <summary>Opt-in: create records that don't exist yet (needed for dynamic hosts). Off = update existing only.</summary>
    public bool AllowDynamic { get; set; }
}

public class HetznerSettings
{
    public string ApiToken { get; set; } = "";   // Hetzner Cloud API token of the project that holds the zone (Bearer, read & write); old DNS Console tokens do not work
    public bool AllowDynamic { get; set; }
}

public class GoDaddySettings
{
    public string ApiKey { get; set; } = "";     // GoDaddy API key + secret ("Authorization: sso-key key:secret")
    public string ApiSecret { get; set; } = "";
    public bool AllowDynamic { get; set; }
}

public class DynDnsSettings
{
    public string UpdateUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public class NetcupSettings
{
    public string CustomerNumber { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiPassword { get; set; } = "";

    /// <summary>Opt-in: allow Matddns to create records that don't exist yet (needed for dynamic hosts). Off = update existing only.</summary>
    public bool AllowDynamic { get; set; }
}

public class NetcupCloudSettings
{
    public string ApiKey { get; set; } = "";   // CloudDNS Bearer key from the CCP: Master Data → API → "API Keys" (64 chars; not the legacy one)

    /// <summary>Opt-in: allow Matddns to create records that don't exist yet (needed for dynamic hosts). Off = update existing only.</summary>
    public bool AllowDynamic { get; set; }
}

public class DomainEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Hostname { get; set; } = "";          // voller FQDN, z.B. home1.h5x.de
    public DnsRecordType Type { get; set; } = DnsRecordType.A;
    public string? RecordName { get; set; }              // Netcup: Host/Record-Teil, z.B. @, www, home1
    public string? Domain { get; set; }                  // Netcup: Zone, z.B. h5x.de

    /// <summary>
    /// The id of the record at the provider when Matddns created it there (Netcup legacy); null = Matddns did not create it (then not written).
    /// Only such a record is deleted at the provider when the entry leaves its group (see <c>OwnedRecords</c>).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderRecordId { get; set; }

    /// <summary>True when Matddns created the record <see cref="ProviderRecordId"/> itself (not written while false).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CreatedByMatddns { get; set; }

    /// <summary>Voller Anzeigename inkl. Typ, z.B. "home1.h5x.de (A)".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Display => $"{Hostname} ({Type})";
}
