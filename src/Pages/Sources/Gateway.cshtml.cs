using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Sources;

/// <summary>A gateway of a UniFi Cloud source: which of those the key sees is used, and what it is called here.</summary>
public class GatewayModel : PageModel
{
    private readonly ConfigService _config;
    private readonly UnifiCloudClient _unifiCloud;
    public GatewayModel(ConfigService config, UnifiCloudClient unifiCloud)
    {
        _config = config;
        _unifiCloud = unifiCloud;
    }

    public SourceGroup Group { get; private set; } = default!;

    /// <summary>The gateway of the page; null for a new one.</summary>
    public SourceEntry? Entry { get; private set; }
    public bool IsNew => Entry == null;

    /// <summary>What the form shows: the saved gateway, or what was chosen and typed when the form comes back.</summary>
    public string? ChosenHost { get; private set; }
    public string? TypedName { get; private set; }

    /// <summary>The gateways the key sees and the source does not have yet.</summary>
    public IReadOnlyList<UnifiCloudClient.HostInfo> Available { get; private set; } = [];

    /// <summary>Why the gateways could not be listed.</summary>
    public string? ListError { get; private set; }

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    // Finds the source and, when one is named, its gateway; answers the way back when one of them does not exist.
    private IActionResult? Load(string? source, string? entry)
    {
        var group = _config.Current.Sources.FirstOrDefault(g => g.Id == source && g.Kind == SourceKind.UnifiCloud);
        if (group == null) { Error = "Source not found."; return RedirectToPage("Index"); }
        Group = group;
        if (string.IsNullOrEmpty(entry)) return null;
        Entry = group.Entries.FirstOrDefault(e => e.Id == entry);
        if (Entry != null) return null;
        Error = "Gateway not found.";
        return ToSource();
    }

    private IActionResult ToSource() => RedirectToPage("Edit", new { id = Group.Id });

    private async Task ListAsync(CancellationToken ct)
    {
        if (!IsNew) return;
        try
        {
            var added = Group.Entries.Select(e => e.InterfaceName).ToHashSet();
            Available = (await _unifiCloud.ListHostsAsync(Group.UnifiCloud?.ApiKey ?? "", ct)).Where(h => !added.Contains(h.Id)).ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ListError = Labels.SourceReason(ex.Message); }
    }

    public async Task<IActionResult> OnGetAsync(string? source, string? entry, CancellationToken ct)
    {
        if (Load(source, entry) is { } away) return away;
        TypedName = Entry?.Label;
        await ListAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(string? source, string? entry, string? HostId, string? Label, CancellationToken ct)
    {
        if (Load(source, entry) is { } away) return away;
        TypedName = (Label ?? "").Trim();
        ChosenHost = HostId;
        await ListAsync(ct);

        // the list of the page tells its name and address, so the entry shows them at once; the updater keeps them fresh afterwards
        var host = Available.FirstOrDefault(h => h.Id == HostId);
        if (IsNew && host == null) ModelState.AddModelError(nameof(HostId), "Please select a gateway.");
        if (!IsNew && TypedName.Length == 0) ModelState.AddModelError(nameof(Label), "Please enter a name.");
        if (!ModelState.IsValid) return Page();

        var name = TypedName.Length > 0 ? TypedName : host!.Name;
        _config.Mutate(c =>
        {
            var g = c.Sources.FirstOrDefault(x => x.Id == Group.Id);
            if (g == null) return;
            if (Entry != null)
            {
                if (g.Entries.FirstOrDefault(e => e.Id == Entry.Id) is { } saved) saved.Label = name;
            }
            else if (g.Entries.All(e => e.InterfaceName != host!.Id))
                g.Entries.Add(new SourceEntry { InterfaceName = host!.Id, Label = name, CurrentIp = host.Ipv4, CurrentIpv6 = host.Ipv6, LastChecked = DateTime.UtcNow });
        });
        Notice = $"Gateway {name} saved.";
        return ToSource();
    }

    public IActionResult OnPostDelete(string? source, string? entry)
    {
        if (Load(source, entry) is { } away) return away;
        if (Entry == null) return ToSource();
        _config.Mutate(c =>
        {
            c.Sources.FirstOrDefault(x => x.Id == Group.Id)?.Entries.RemoveAll(e => e.Id == Entry.Id);
            c.DropSourceEntries([Entry.Id]);
        });
        Notice = $"Gateway {Entry.Label} deleted.";
        return ToSource();
    }
}
