using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Rules;

public class DynamicModel : PageModel
{
    private readonly ConfigService _config;
    private readonly HistoryService _history;
    public DynamicModel(ConfigService config, HistoryService history)
    {
        _config = config;
        _history = history;
    }

    /// <summary>The fields of the page as they are posted; shown again when a value was refused, so nothing typed is lost.</summary>
    public sealed class DynamicForm
    {
        public string? Id { get; set; }
        public string? DynamicSourceId { get; set; }
        public string? DomainGroupId { get; set; }
        public string? DynamicZone { get; set; }
        public string? DynamicPrefix { get; set; }
        public bool Enabled { get; set; }
    }

    /// <summary>The latest records this receiver wrote, newest first.</summary>
    public IReadOnlyList<IpChange> History { get; private set; } = [];

    public Rule? RuleItem { get; private set; }
    public bool IsNew => RuleItem == null;
    public DynamicForm Form { get; private set; } = new() { Enabled = true };

    /// <summary>The state of the rule as every page tells it; null for a new one.</summary>
    public RuleView? View { get; private set; }
    public List<SourceGroup> PushSources { get; private set; } = new();
    public List<DomainGroup> ZoneGroups { get; private set; } = new();

    /// <summary>What has to exist before a dynamic rule can be made (only the first missing part), or null.</summary>
    public FirstItem? Missing
        => !IsNew ? null
            : PushSources.Count == 0 ? FirstItem.Source with { Title = "No DynDNS Server yet", Text = "A dynamic rule needs a source of the type DynDNS Server." }
            : ZoneGroups.Count == 0 ? FirstItem.DomainGroup with { Title = "No domain group for it yet", Text = "A dynamic rule needs a domain group of Netcup, Cloudflare, Hetzner or GoDaddy." }
            : null;

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    // What the page offers, and what it tells about a saved rule.
    private void Load()
    {
        var cfg = _config.Current;
        PushSources = cfg.Sources.Where(s => s.Kind == SourceKind.Push).ToList();
        ZoneGroups = cfg.Domains.Where(d => RecordWriter.CanCreate(d.Kind)).ToList();
        if (RuleItem == null) return;
        View = RuleView.Of(RuleItem, cfg, _history);
        History = _history.OfRule(RuleItem.Id);
    }

    private Rule? Find(string? id) => _config.Current.Rules.FirstOrDefault(r => r.Id == id && r.Dynamic);

    private IActionResult Unknown()
    {
        Error = "Dynamic rule not found.";
        return RedirectToPage("Index");
    }

    public IActionResult OnGet(string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            RuleItem = Find(id);
            if (RuleItem == null) return Unknown();
            Form = new DynamicForm
            {
                Id = RuleItem.Id,
                DynamicSourceId = RuleItem.DynamicSourceId,
                DomainGroupId = RuleItem.DomainGroupId,
                DynamicZone = RuleItem.DynamicZone,
                DynamicPrefix = RuleItem.DynamicPrefix,
                Enabled = RuleItem.Enabled,
            };
        }
        Load();
        return Page();
    }

    public IActionResult OnPostCreate(DynamicForm form) => Store(form, null);

    public IActionResult OnPostSave(DynamicForm form)
    {
        var rule = Find(form.Id);
        return rule == null ? Unknown() : Store(form, rule);
    }

    private IActionResult Store(DynamicForm form, Rule? stored)
    {
        RuleItem = stored;
        Form = form;
        Load();
        if (PushSources.All(s => s.Id != form.DynamicSourceId)) ModelState.AddModelError(nameof(form.DynamicSourceId), "Please select a source.");
        if (ZoneGroups.All(d => d.Id != form.DomainGroupId)) ModelState.AddModelError(nameof(form.DomainGroupId), "Please select a domain group.");
        var zone = (form.DynamicZone ?? "").Trim().Trim('.');
        var prefix = (form.DynamicPrefix ?? "").Trim().Trim('.');
        if (!InputCheck.IsHostname(zone)) ModelState.AddModelError(nameof(form.DynamicZone), "Please enter the zone, for example example.com.");
        if (prefix.Length > 0 && !InputCheck.IsHostname(prefix)) ModelState.AddModelError(nameof(form.DynamicPrefix), "Only letters, digits, hyphens and dots are allowed.");
        if (!ModelState.IsValid) return Page();

        var id = stored?.Id ?? "";
        _config.Mutate(c =>
        {
            // push-driven: neither the clock nor a change of a source runs it
            var r = stored == null ? new Rule { Dynamic = true, OnChange = false, IntervalSeconds = 0 } : c.Rules.FirstOrDefault(x => x.Id == stored.Id && x.Dynamic);
            if (r == null) return;
            if (stored == null) { c.Rules.Add(r); id = r.Id; }
            r.Enabled = form.Enabled;
            r.DynamicSourceId = form.DynamicSourceId!;
            r.DomainGroupId = form.DomainGroupId!;
            r.DynamicZone = zone;
            r.DynamicPrefix = prefix;
        });
        Notice = $"Dynamic rule {NameOf(id)} saved.";
        return RedirectToPage("Dynamic", new { id });
    }

    public IActionResult OnPostDelete(string Id)
    {
        var name = NameOf(Id);
        _config.Mutate(c => c.Rules.RemoveAll(r => r.Id == Id && r.Dynamic));
        Notice = $"Dynamic rule {name} deleted.";
        return RedirectToPage("Index");
    }

    // What the messages call the rule: its namespace.
    private string NameOf(string id) => _config.Read(c => c.Rules.FirstOrDefault(r => r.Id == id) is { } rule ? RuleView.NameOf(rule, c) : "");
}
