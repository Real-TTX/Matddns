using Matddns.Models;
using Matddns.Services;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Matddns.Pages.Domains;

/// <summary>
/// The fields of the domain group page as they are posted. The page shows them again when a value was refused, so nothing typed is lost; a password, token or
/// key is never written back into the page.
/// </summary>
public sealed class DomainForm
{
    public string? Id { get; set; }
    public string? Name { get; set; }

    /// <summary>The provider; null while none is chosen. The DynDNS providers share one kind and differ in <see cref="DynUrl"/>.</summary>
    public DomainKind? Kind { get; set; }

    public string? DynUrl { get; set; }
    public string? DynUser { get; set; }
    public string? DynPass { get; set; }

    public string? NcCustomer { get; set; }
    public string? NcKey { get; set; }
    public string? NcPass { get; set; }
    public bool NcAllowDynamic { get; set; }

    public string? NcloudKey { get; set; }
    public bool NcloudAllowDynamic { get; set; }

    public string? CfToken { get; set; }
    public bool CfAllowDynamic { get; set; }

    public string? HzToken { get; set; }
    public bool HzAllowDynamic { get; set; }

    public string? GdKey { get; set; }
    public string? GdSecret { get; set; }
    public bool GdAllowDynamic { get; set; }

    public string? MdUrl { get; set; }
    public string? MdToken { get; set; }

    /// <summary>The form of a group that exists, or of a new one.</summary>
    public static DomainForm Of(DomainGroup? g) => g == null
        ? new DomainForm()
        : new DomainForm
        {
            Id = g.Id,
            Name = g.Name,
            Kind = g.Kind,
            DynUrl = g.DynDns?.UpdateUrl,
            DynUser = g.DynDns?.Username,
            NcCustomer = g.Netcup?.CustomerNumber,
            NcAllowDynamic = g.Netcup?.AllowDynamic == true,
            NcloudAllowDynamic = g.NetcupCloud?.AllowDynamic == true,
            CfAllowDynamic = g.Cloudflare?.AllowDynamic == true,
            HzAllowDynamic = g.Hetzner?.AllowDynamic == true,
            GdAllowDynamic = g.GoDaddy?.AllowDynamic == true,
            MdUrl = g.Matddns?.BaseUrl,
        };

    /// <summary>Checks the form before it is saved. <paramref name="stored"/> is the group as it is saved: a secret left empty keeps its value.</summary>
    public void Check(DomainGroup? stored, ModelStateDictionary errors)
    {
        void Need(string field, string? value, string? kept, string message)
        {
            if (string.IsNullOrWhiteSpace(value) && string.IsNullOrEmpty(kept)) errors.AddModelError(field, message);
        }

        if (Kind == null) errors.AddModelError(nameof(Kind), "Please select a provider.");
        if (string.IsNullOrWhiteSpace(Name)) errors.AddModelError(nameof(Name), "Please enter a name.");
        switch (Kind)
        {
            case DomainKind.DynDns:
                if (!InputCheck.IsHttpUrl(DynUrl)) errors.AddModelError(nameof(DynUrl), "Please enter the update URL, for example https://example.org/nic/update?hostname={hostname}&myip={ipv4}.");
                break;
            case DomainKind.Netcup:
                Need(nameof(NcCustomer), NcCustomer, null, "Please enter the customer number.");
                Need(nameof(NcKey), NcKey, stored?.Netcup?.ApiKey, "Please enter the API key.");
                Need(nameof(NcPass), NcPass, stored?.Netcup?.ApiPassword, "Please enter the API password.");
                break;
            case DomainKind.NetcupCloud:
                Need(nameof(NcloudKey), NcloudKey, stored?.NetcupCloud?.ApiKey, "Please enter the API key.");
                break;
            case DomainKind.Cloudflare:
                Need(nameof(CfToken), CfToken, stored?.Cloudflare?.ApiToken, "Please enter the API token.");
                break;
            case DomainKind.Hetzner:
                Need(nameof(HzToken), HzToken, stored?.Hetzner?.ApiToken, "Please enter the API token.");
                break;
            case DomainKind.GoDaddy:
                Need(nameof(GdKey), GdKey, stored?.GoDaddy?.ApiKey, "Please enter the API key.");
                Need(nameof(GdSecret), GdSecret, stored?.GoDaddy?.ApiSecret, "Please enter the API secret.");
                break;
            case DomainKind.Matddns:
                if (!InputCheck.IsHttpUrl(MdUrl)) errors.AddModelError(nameof(MdUrl), "Please enter the address of the other Matddns, for example https://dyndns.example.com.");
                Need(nameof(MdToken), MdToken, stored?.Matddns?.Token, "Please enter the token.");
                break;
        }
    }

    /// <summary>Writes the form into the group, a new one or a saved one; an empty secret keeps the stored one.</summary>
    public void ApplyTo(DomainGroup g)
    {
        static string Trim(string? value) => (value ?? "").Trim();
        static string Keep(string? typed, string stored) => Trim(typed) is { Length: > 0 } secret ? secret : stored;

        g.Name = Trim(Name);
        switch (g.Kind)
        {
            case DomainKind.DynDns:
                g.DynDns ??= new DynDnsSettings();
                g.DynDns.UpdateUrl = Trim(DynUrl);
                g.DynDns.Username = DynUser ?? "";
                if (!string.IsNullOrEmpty(DynPass)) g.DynDns.Password = DynPass;
                break;
            case DomainKind.Netcup:
                g.Netcup ??= new NetcupSettings();
                g.Netcup.CustomerNumber = Trim(NcCustomer);
                g.Netcup.ApiKey = Keep(NcKey, g.Netcup.ApiKey);
                if (!string.IsNullOrEmpty(NcPass)) g.Netcup.ApiPassword = NcPass;
                g.Netcup.AllowDynamic = NcAllowDynamic;
                break;
            case DomainKind.NetcupCloud:
                g.NetcupCloud ??= new NetcupCloudSettings();
                g.NetcupCloud.ApiKey = Keep(NcloudKey, g.NetcupCloud.ApiKey);
                g.NetcupCloud.AllowDynamic = NcloudAllowDynamic;
                break;
            case DomainKind.Cloudflare:
                g.Cloudflare ??= new CloudflareSettings();
                g.Cloudflare.ApiToken = Keep(CfToken, g.Cloudflare.ApiToken);
                g.Cloudflare.AllowDynamic = CfAllowDynamic;
                break;
            case DomainKind.Hetzner:
                g.Hetzner ??= new HetznerSettings();
                g.Hetzner.ApiToken = Keep(HzToken, g.Hetzner.ApiToken);
                g.Hetzner.AllowDynamic = HzAllowDynamic;
                break;
            case DomainKind.GoDaddy:
                g.GoDaddy ??= new GoDaddySettings();
                g.GoDaddy.ApiKey = Keep(GdKey, g.GoDaddy.ApiKey);
                g.GoDaddy.ApiSecret = Keep(GdSecret, g.GoDaddy.ApiSecret);
                g.GoDaddy.AllowDynamic = GdAllowDynamic;
                break;
            case DomainKind.Matddns:
                g.Matddns ??= new MatddnsLinkSettings();
                g.Matddns.BaseUrl = Trim(MdUrl);
                g.Matddns.Token = Keep(MdToken, g.Matddns.Token);
                break;
        }
    }
}
