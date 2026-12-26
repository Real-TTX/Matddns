using System.Net.Sockets;
using Matddns.Models;
using Matddns.Services;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Matddns.Pages.Sources;

/// <summary>
/// The fields of the source page as they are posted. The page shows them again when a value was refused or the connection was tested, so nothing typed is lost;
/// a password, token or key is never written back into the page.
/// </summary>
public sealed class SourceForm
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public SourceKind Kind { get; set; }
    public int? IntervalSeconds { get; set; }

    public string? UniUrl { get; set; }
    public string? UniSite { get; set; }
    public string? UniUser { get; set; }
    public string? UniPass { get; set; }
    public bool UniIgnoreCert { get; set; }

    public string? StaticIp { get; set; }
    public string? StaticIpv6 { get; set; }

    public string? DnsHost { get; set; }

    public string? FbUrl { get; set; }
    public string? FbUser { get; set; }
    public string? FbPass { get; set; }
    public bool FbIgnoreCert { get; set; }

    public string? UcKey { get; set; }

    public string? MdUrl { get; set; }
    public string? MdToken { get; set; }

    /// <summary>The form of a source that exists, or of a new one.</summary>
    public static SourceForm Of(SourceGroup? g) => g == null
        ? new SourceForm { IntervalSeconds = 60, UniSite = "default", UniIgnoreCert = true }
        : new SourceForm
        {
            Id = g.Id,
            Name = g.Name,
            Kind = g.Kind,
            IntervalSeconds = g.IntervalSeconds,
            UniUrl = g.Unifi?.BaseUrl,
            UniSite = g.Unifi?.Site ?? "default",
            UniUser = g.Unifi?.Username,
            UniIgnoreCert = g.Unifi?.IgnoreCertificate != false,
            StaticIp = g.Static?.Ip,
            StaticIpv6 = g.Static?.Ipv6,
            DnsHost = g.Dns?.Hostname,
            FbUrl = g.Fritzbox?.BaseUrl,
            FbUser = g.Fritzbox?.Username,
            FbIgnoreCert = g.Fritzbox?.IgnoreCertificate == true,
            MdUrl = g.Matddns?.BaseUrl,
        };

    /// <summary>A form that is shown again: the fields of the other types were not posted and get their first values back.</summary>
    public void FillUnposted()
    {
        IntervalSeconds ??= 60;
        if (Kind != SourceKind.Unifi) (UniSite, UniIgnoreCert) = ("default", true);
    }

    /// <summary>Checks what Matddns needs to ask the source. <paramref name="stored"/> is the source as it is saved: a secret left empty keeps its value.</summary>
    public void CheckConnection(SourceGroup? stored, ModelStateDictionary errors)
    {
        void Need(string field, string? value, string? kept, string message)
        {
            if (string.IsNullOrWhiteSpace(value) && string.IsNullOrEmpty(kept)) errors.AddModelError(field, message);
        }

        switch (Kind)
        {
            case SourceKind.Unifi:
                if (!InputCheck.IsHttpUrl(UniUrl)) errors.AddModelError(nameof(UniUrl), "Please enter the address of the console, for example https://192.168.1.1.");
                Need(nameof(UniUser), UniUser, null, "Please enter the username.");
                Need(nameof(UniPass), UniPass, stored?.Unifi?.Password, "Please enter the password.");
                break;
            case SourceKind.Static:
                var (ipv4, ipv6) = (Trim(StaticIp), Trim(StaticIpv6));
                if (ipv4.Length == 0 && ipv6.Length == 0) errors.AddModelError(nameof(StaticIp), "Please enter an IPv4 or an IPv6 address.");
                if (ipv4.Length > 0 && !InputCheck.IsIp(ipv4, AddressFamily.InterNetwork)) errors.AddModelError(nameof(StaticIp), $"{ipv4} is not an IPv4 address. Example: 203.0.113.10.");
                if (ipv6.Length > 0 && !InputCheck.IsIp(ipv6, AddressFamily.InterNetworkV6)) errors.AddModelError(nameof(StaticIpv6), $"{ipv6} is not an IPv6 address. Example: 2001:db8::1.");
                break;
            case SourceKind.Dns:
                if (!InputCheck.IsHostname(DnsHost)) errors.AddModelError(nameof(DnsHost), "Please enter a hostname, for example xxxxxxxx.myfritz.net.");
                break;
            case SourceKind.Fritzbox: // empty = the default address
                if (Trim(FbUrl).Length > 0 && !InputCheck.IsHttpUrl(FbUrl)) errors.AddModelError(nameof(FbUrl), "Please enter the address of the FRITZ!Box, for example http://fritz.box:49000.");
                break;
            case SourceKind.UnifiCloud:
                Need(nameof(UcKey), UcKey, stored?.UnifiCloud?.ApiKey, "Please enter the API key.");
                break;
            case SourceKind.Matddns:
                if (!InputCheck.IsHttpUrl(MdUrl)) errors.AddModelError(nameof(MdUrl), "Please enter the address of the other Matddns, for example https://dyndns.example.com.");
                Need(nameof(MdToken), MdToken, stored?.Matddns?.Token, "Please enter the token.");
                break;
        }
    }

    /// <summary>Checks the whole form before it is saved.</summary>
    public void Check(SourceGroup? stored, ModelStateDictionary errors)
    {
        if (string.IsNullOrWhiteSpace(Name)) errors.AddModelError(nameof(Name), "Please enter a name.");
        CheckConnection(stored, errors);
        if (IsPolled(Kind) && IntervalSeconds is < 15) errors.AddModelError(nameof(IntervalSeconds), "Please enter at least 15 seconds.");
    }

    /// <summary>Whether Matddns asks a source of this kind by the clock: a static address has nothing to ask, and a router reports by itself.</summary>
    public static bool IsPolled(SourceKind kind) => kind is not (SourceKind.Static or SourceKind.Push);

    /// <summary>Whether the connection of this kind can be tried out.</summary>
    public static bool IsTestable(SourceKind kind) => IsPolled(kind);

    /// <summary>Writes the form into the source, a new one or a saved one; an empty secret keeps the stored one.</summary>
    public void ApplyTo(SourceGroup g)
    {
        g.Name = Trim(Name);
        if (g.Kind == SourceKind.Push) g.IntervalSeconds = 0; // push-driven, never polled
        else if (IntervalSeconds is { } seconds) g.IntervalSeconds = seconds;

        switch (g.Kind)
        {
            case SourceKind.Unifi: // its entries, one per WAN, come with the first answer
                g.Unifi = ToUnifi(g);
                break;
            case SourceKind.Static:
                g.Static ??= new StaticSettings();
                g.Static.Ip = Trim(StaticIp);
                g.Static.Ipv6 = Trim(StaticIpv6);
                var entry = SingleEntry(g, "Static IP");
                entry.CurrentIp = g.Static.Ip.Length == 0 ? null : g.Static.Ip;
                entry.CurrentIpv6 = g.Static.Ipv6.Length == 0 ? null : g.Static.Ipv6;
                entry.LastChecked = DateTime.UtcNow;
                entry.LastError = null;
                break;
            case SourceKind.Push:
                g.Push ??= new PushSettings { Token = PushReceiver.NewToken() };
                SingleEntry(g, "Pushed IP");
                break;
            case SourceKind.Dns:
                g.Dns = new DnsSettings { Hostname = Trim(DnsHost) };
                SingleEntry(g, g.Dns.Hostname).Label = g.Dns.Hostname;
                AskAgain(g);
                break;
            case SourceKind.Fritzbox:
                g.Fritzbox = ToFritzbox(g);
                SingleEntry(g, "FRITZ!Box WAN");
                AskAgain(g);
                break;
            case SourceKind.UnifiCloud: // its entries are the gateways that are picked
                g.UnifiCloud = ToCloud(g);
                AskAgain(g);
                break;
            case SourceKind.Matddns: // its entries are mirrored from the other Matddns
                g.Matddns = ToPeer(g);
                AskAgain(g);
                break;
            default:
                SingleEntry(g, "Public IP");
                break;
        }
    }

    // The settings of each kind as they are typed, with the stored secret where the field was left empty (for saving and for the test).
    public UnifiSettings ToUnifi(SourceGroup? stored) => new()
    {
        BaseUrl = Trim(UniUrl),
        Site = Trim(UniSite) is { Length: > 0 } site ? site : "default",
        Username = UniUser ?? "",
        Password = string.IsNullOrEmpty(UniPass) ? stored?.Unifi?.Password ?? "" : UniPass,
        IgnoreCertificate = UniIgnoreCert,
    };

    public FritzboxSettings ToFritzbox(SourceGroup? stored) => new()
    {
        BaseUrl = Trim(FbUrl) is { Length: > 0 } url ? url : "http://fritz.box:49000",
        Username = FbUser ?? "",
        Password = string.IsNullOrEmpty(FbPass) ? stored?.Fritzbox?.Password ?? "" : FbPass,
        IgnoreCertificate = FbIgnoreCert,
    };

    public UnifiCloudSettings ToCloud(SourceGroup? stored) => new() { ApiKey = Trim(UcKey) is { Length: > 0 } key ? key : stored?.UnifiCloud?.ApiKey ?? "" };

    public MatddnsLinkSettings ToPeer(SourceGroup? stored) => new()
    {
        BaseUrl = Trim(MdUrl),
        Token = Trim(MdToken) is { Length: > 0 } token ? token : stored?.Matddns?.Token ?? "",
    };

    /// <summary>Whether a secret was typed: it is not written back into the page and has to be typed again.</summary>
    public bool HasSecret => !string.IsNullOrEmpty(UniPass) || !string.IsNullOrEmpty(FbPass) || !string.IsNullOrEmpty(UcKey) || !string.IsNullOrEmpty(MdToken);

    private static string Trim(string? value) => (value ?? "").Trim();

    private static SourceEntry SingleEntry(SourceGroup g, string label)
    {
        if (g.Entries.Count == 0) g.Entries.Add(new SourceEntry { Label = label });
        return g.Entries[0];
    }

    // An entry without a last check is due in the next pass.
    private static void AskAgain(SourceGroup g)
    {
        foreach (var entry in g.Entries) entry.LastChecked = null;
    }
}
