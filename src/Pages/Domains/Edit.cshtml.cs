using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Domains;

public class EditModel : PageModel
{
    private readonly ConfigService _config;
    private readonly HistoryService _history;
    public EditModel(ConfigService config, HistoryService history)
    {
        _config = config;
        _history = history;
    }

    public DomainGroup? Group { get; private set; }
    public bool IsNew => Group == null;

    /// <summary>What the form shows: the saved group, or what was typed when the form comes back.</summary>
    public DomainForm Form { get; private set; } = DomainForm.Of(null);

    /// <summary>The records of the group, each with the state of its rule (null = none keeps it).</summary>
    public IReadOnlyList<(DomainEntry Entry, RuleView? Rule)> Records { get; private set; } = [];

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    // Takes the group and its records; false when it does not exist.
    private bool Load(string? id)
    {
        var cfg = _config.Current;
        Group = cfg.Domains.FirstOrDefault(g => g.Id == id);
        if (Group == null) return false;
        Records = Group.Entries.Select(e => (e, RuleView.OfEntry(e, cfg, _history))).ToList();
        return true;
    }

    private IActionResult Unknown()
    {
        Error = "Domain group not found.";
        return RedirectToPage("Index");
    }

    public IActionResult OnGet(string? id)
    {
        if (string.IsNullOrEmpty(id)) return Page();
        if (!Load(id)) return Unknown();
        Form = DomainForm.Of(Group);
        return Page();
    }

    public IActionResult OnPostCreate(DomainForm form)
    {
        Form = form;
        form.Check(null, ModelState);
        if (!ModelState.IsValid) return Page();

        var g = new DomainGroup { Kind = form.Kind!.Value };
        form.ApplyTo(g);
        _config.Mutate(c => c.Domains.Add(g));
        Notice = $"Domain group {g.Name} saved. Now add a record.";
        return RedirectToPage("Record", new { group = g.Id });
    }

    public IActionResult OnPostSave(DomainForm form)
    {
        if (!Load(form.Id)) return Unknown();
        Form = form;
        form.Kind = Group!.Kind; // the kind of a group never changes
        form.Check(Group, ModelState);
        if (!ModelState.IsValid) return Page();

        _config.Mutate(c =>
        {
            var g = c.Domains.FirstOrDefault(x => x.Id == form.Id);
            if (g == null) return;
            foreach (var r in c.Rules.Where(r => r.DomainGroupId == g.Id)) r.FailCount = 0; // new credentials: start again at the shortest wait
            form.ApplyTo(g);
        });
        Notice = $"Domain group {NameOf(form.Id!)} saved.";
        return RedirectToPage("Edit", new { id = form.Id });
    }

    public IActionResult OnPostDelete(string Id)
    {
        var name = NameOf(Id);
        _config.Mutate(c =>
        {
            c.Domains.RemoveAll(g => g.Id == Id);
            c.Rules.RemoveAll(r => r.DomainGroupId == Id);
        });
        Notice = $"Domain group {name} deleted.";
        return RedirectToPage("Index");
    }

    // What the messages call the group.
    private string NameOf(string id) => _config.Read(c => c.Domains.FirstOrDefault(g => g.Id == id)?.Name) ?? "";
}
