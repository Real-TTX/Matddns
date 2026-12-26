using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Sources;

public class EditModel : PageModel
{
    private readonly ConfigService _config;
    private readonly UnifiClient _unifi;
    private readonly PublicIpClient _publicIp;
    private readonly DnsLookupClient _dns;
    private readonly FritzboxClient _fritz;
    private readonly UnifiCloudClient _unifiCloud;
    private readonly MatddnsClient _matddns;
    private readonly SourceAttempts _attempts;

    public EditModel(ConfigService config, UnifiClient unifi, PublicIpClient publicIp, DnsLookupClient dns, FritzboxClient fritz, UnifiCloudClient unifiCloud, MatddnsClient matddns, SourceAttempts attempts)
    {
        _config = config;
        _unifi = unifi;
        _publicIp = publicIp;
        _dns = dns;
        _fritz = fritz;
        _unifiCloud = unifiCloud;
        _matddns = matddns;
        _attempts = attempts;
    }

    public SourceGroup? Group { get; private set; }

    /// <summary>What the form shows: the saved source, or what was typed when the form comes back.</summary>
    public SourceForm Form { get; private set; } = SourceForm.Of(null);

    /// <summary>How the last question to the source ended; null = not asked since the start.</summary>
    public SourceAttempt? Attempt => Group == null ? null : _attempts.Of(Group.Id);
    public bool IsNew => Group == null;

    /// <summary>Where the browser reached Matddns: what the router needs too, unless it is this very machine.</summary>
    public string BaseUrl => $"{Request.Scheme}://{Request.Host}";
    public bool OpenedLocally => Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]" or "::1";

    /// <summary>A dynamic rule pointing at this source, if any.</summary>
    public Rule? DynamicRule => Group == null ? null : _config.Current.Rules.FirstOrDefault(r => r.Dynamic && r.DynamicSourceId == Group.Id);

    /// <summary>What "Test connection" found: whether the source answered, with its addresses or the reason.</summary>
    public sealed record TestOutcome(bool Ok, string Title, string? Details = null);

    public TestOutcome? Test { get; private set; }

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public IActionResult OnGet(string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            Group = Find(id);
            if (Group == null) return Unknown();
            Form = SourceForm.Of(Group);
        }
        return Page();
    }

    private SourceGroup? Find(string? id) => _config.Current.Sources.FirstOrDefault(g => g.Id == id);

    private IActionResult Unknown()
    {
        Error = "Source not found.";
        return RedirectToPage("Index");
    }

    // The page again with everything that was typed: a value was refused, or the connection was tested.
    private IActionResult Again(SourceForm form)
    {
        Form = form;
        Form.FillUnposted();
        return Page();
    }

    public IActionResult OnPostCreate(SourceForm form)
    {
        form.Check(null, ModelState);
        if (!ModelState.IsValid) return Again(form);

        var g = new SourceGroup { Kind = form.Kind };
        form.ApplyTo(g);
        _config.Mutate(c => c.Sources.Add(g));
        if (g.Kind == SourceKind.UnifiCloud)
        {
            Notice = $"Source {g.Name} saved. Now add a gateway.";
            return RedirectToPage("Gateway", new { source = g.Id });
        }
        Notice = g.Kind == SourceKind.Push ? $"Source {g.Name} saved. Now set up your router." : $"Source {g.Name} saved.";
        return RedirectToPage("Edit", new { id = g.Id });
    }

    public IActionResult OnPostSave(SourceForm form)
    {
        Group = Find(form.Id);
        if (Group == null) return Unknown();
        form.Kind = Group.Kind; // the kind of a source never changes
        form.Check(Group, ModelState);
        if (!ModelState.IsValid) return Again(form);

        _config.Mutate(c =>
        {
            if (c.Sources.FirstOrDefault(x => x.Id == form.Id) is { } g) form.ApplyTo(g);
        });
        _attempts.AskAgain(Group.Id);
        Notice = $"Source {NameOf(Group.Id)} saved.";
        return RedirectToPage("Edit", new { id = Group.Id });
    }

    public IActionResult OnPostRegenerateToken(string Id)
    {
        _config.Mutate(c =>
        {
            var g = c.Sources.FirstOrDefault(x => x.Id == Id);
            if (g?.Push != null) g.Push.Token = PushReceiver.NewToken();
        });
        Notice = "New token created. Enter it in your router.";
        return RedirectToPage("Edit", new { id = Id });
    }

    public IActionResult OnPostDelete(string Id)
    {
        var name = NameOf(Id);
        _config.Mutate(c =>
        {
            var g = c.Sources.FirstOrDefault(x => x.Id == Id);
            if (g == null) return;
            c.Sources.Remove(g);
            c.DropSourceEntries(g.Entries.Select(e => e.Id).ToHashSet());
        });
        Notice = $"Source {name} deleted.";
        return RedirectToPage("Index");
    }

    // What the messages call the source.
    private string NameOf(string id) => _config.Read(c => c.Sources.FirstOrDefault(x => x.Id == id)?.Name) ?? "";

    /// <summary>Removes a WAN that the console no longer has (one that is still there comes back with the next answer).</summary>
    public IActionResult OnPostDeleteEntry(string Id, string EntryId)
    {
        var label = _config.Read(c => c.Sources.FirstOrDefault(x => x.Id == Id)?.Entries.FirstOrDefault(e => e.Id == EntryId)?.Label) ?? "";
        _config.Mutate(c =>
        {
            var g = c.Sources.FirstOrDefault(x => x.Id == Id);
            g?.Entries.RemoveAll(e => e.Id == EntryId);
            c.DropSourceEntries([EntryId]);
        });
        Notice = $"{label} removed.";
        return RedirectToPage("Edit", new { id = Id });
    }

    public IActionResult OnPostRefresh(string Id)
    {
        _config.Mutate(c =>
        {
            var g = c.Sources.FirstOrDefault(x => x.Id == Id);
            if (g == null) return;
            foreach (var e in g.Entries) e.LastChecked = null;
        });
        _attempts.AskAgain(Id);
        Notice = $"Source {NameOf(Id)} is checked in a few seconds.";
        return RedirectToPage("Edit", new { id = Id });
    }

    /// <summary>Asks the source with what is in the form now, saved or not. An empty secret is the stored one; nothing is saved.</summary>
    public async Task<IActionResult> OnPostTestAsync(SourceForm form, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(form.Id))
        {
            Group = Find(form.Id);
            if (Group == null) return Unknown();
            form.Kind = Group.Kind;
        }
        form.CheckConnection(Group, ModelState);
        if (!ModelState.IsValid || !SourceForm.IsTestable(form.Kind)) return Again(form);

        try { Test = await AskAsync(form, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var reason = Labels.SourceReason(ex.Message);
            Test = new TestOutcome(false, reason, reason == ex.Message ? null : ex.Message);
        }
        return Again(form);
    }

    private async Task<TestOutcome> AskAsync(SourceForm form, CancellationToken ct)
    {
        static string Found(params string?[] addresses) => string.Join(", ", addresses.Where(a => !string.IsNullOrEmpty(a)));
        static TestOutcome Of(string addresses, string nothing) => addresses.Length > 0 ? new(true, "The connection works.", addresses) : new(false, nothing);

        switch (form.Kind)
        {
            case SourceKind.Unifi:
                var wans = await _unifi.GetWansAsync(form.ToUnifi(Group), ct);
                return Of(string.Join(", ", wans.Select(w => $"{(string.IsNullOrEmpty(w.DisplayName) ? w.Name : w.DisplayName)}: {(w.Up ? w.Ip ?? "no address" : "down")}")),
                    "The console answers, but it has no WAN. Check the site.");
            case SourceKind.UnifiCloud:
                var gateways = await _unifiCloud.ListHostsAsync(form.ToCloud(Group).ApiKey, ct);
                return Of(string.Join(", ", gateways.Select(h => $"{h.Name}: {h.Ipv4 ?? h.Ipv6 ?? "no address"}")), "The key works, but it sees no gateway.");
            case SourceKind.Dns:
                var (v4, v6) = await _dns.ResolveAsync(form.DnsHost!.Trim(), ct);
                return Of(Found(v4, v6), $"{form.DnsHost.Trim()} has no address.");
            case SourceKind.Fritzbox:
                var wan = await _fritz.GetWanAsync(form.ToFritzbox(Group), ct);
                return Of(Found(wan.Ipv4, wan.Ipv6), "The FRITZ!Box answers, but it has no public address.");
            case SourceKind.Matddns:
                var remote = await _matddns.PullAsync(form.ToPeer(Group), ct);
                return Of(string.Join(", ", remote.Select(r => $"{r.Label}: {r.Ipv4 ?? r.Ipv6 ?? "no address"}")), "The other Matddns answers, but it has no source.");
            default:
                return Of(Found(await _publicIp.GetPublicIpAsync(ct)), "No public address was found.");
        }
    }
}
