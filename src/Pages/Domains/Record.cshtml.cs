using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Domains;

/// <summary>A record of a domain group: its name and type, and how the rule that keeps it is doing.</summary>
public class RecordModel : PageModel
{
    private readonly ConfigService _config;
    private readonly HistoryService _history;
    public RecordModel(ConfigService config, HistoryService history)
    {
        _config = config;
        _history = history;
    }

    /// <summary>The fields of the page as they are posted: the full name, or with a provider that has zones the record and its zone.</summary>
    public sealed class RecordForm
    {
        public string? Hostname { get; set; }
        public string? RecordName { get; set; }
        public string? DomainZone { get; set; }
        public DnsRecordType Type { get; set; }
    }

    public DomainGroup Group { get; private set; } = default!;

    /// <summary>The record of the page; null for a new one.</summary>
    public DomainEntry? Entry { get; private set; }
    public bool IsNew => Entry == null;
    public RecordForm Form { get; private set; } = new();

    /// <summary>The state of the rule that keeps the record; null when there is none.</summary>
    public RuleView? Rule { get; private set; }

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    // Finds the group and, when one is named, its record; answers the way back when one of them does not exist.
    private IActionResult? Load(string? group, string? entry)
    {
        var cfg = _config.Current;
        var found = cfg.Domains.FirstOrDefault(d => d.Id == group);
        if (found == null) { Error = "Domain group not found."; return RedirectToPage("Index"); }
        Group = found;
        if (string.IsNullOrEmpty(entry)) return null;
        Entry = found.Entries.FirstOrDefault(e => e.Id == entry);
        if (Entry == null) { Error = "Record not found."; return ToGroup(); }
        Rule = RuleView.OfEntry(Entry, cfg, _history);
        return null;
    }

    private IActionResult ToGroup() => RedirectToPage("Edit", new { id = Group.Id });

    public IActionResult OnGet(string? group, string? entry)
    {
        if (Load(group, entry) is { } away) return away;
        Form = Entry == null
            ? new RecordForm { DomainZone = Group.Entries.LastOrDefault()?.Domain } // usually one more record of the same zone
            : new RecordForm { Hostname = Entry.Hostname, RecordName = Entry.RecordName, DomainZone = Entry.Domain, Type = Entry.Type };
        return Page();
    }

    /// <summary>Saves the record, a new one or a changed one; <paramref name="next"/>: go on with another new one.</summary>
    public IActionResult OnPostSave(string? group, string? entry, RecordForm form, bool next)
    {
        if (Load(group, entry) is { } away) return away;
        Form = form;

        string fqdn, field;
        string? record = null, zone = null;
        if (Group.IsZoneBased)
        {
            zone = (form.DomainZone ?? "").Trim().TrimEnd('.');
            record = string.IsNullOrWhiteSpace(form.RecordName) ? "@" : form.RecordName.Trim().TrimEnd('.');
            fqdn = InputCheck.RecordFqdn(record, zone);
            field = nameof(form.RecordName);
            if (!InputCheck.IsHostname(zone)) ModelState.AddModelError(nameof(form.DomainZone), "Please enter the zone, for example example.com.");
            else if (!InputCheck.IsRecordName(fqdn)) ModelState.AddModelError(field, $"{record} is not a valid name. Example: home.");
        }
        else
        {
            fqdn = (form.Hostname ?? "").Trim().TrimEnd('.');
            field = nameof(form.Hostname);
            if (form.Type == DnsRecordType.CNAME) form.Type = DnsRecordType.A; // DynDNS cannot set CNAME
            if (!InputCheck.IsRecordName(fqdn)) ModelState.AddModelError(field, "Please enter the full name, for example home.example.com.");
        }
        if (ModelState.IsValid && Group.Entries.Any(e => e.Id != Entry?.Id && e.Type == form.Type && e.Hostname.Equals(fqdn, StringComparison.OrdinalIgnoreCase)))
            ModelState.AddModelError(field, $"{fqdn} ({form.Type}) is already in this group.");
        if (!ModelState.IsValid) return Page();

        _config.Mutate(c =>
        {
            var g = c.Domains.FirstOrDefault(x => x.Id == Group.Id);
            if (g == null) return;
            // a changed record keeps its id: its rule stays and writes the new name in the next pass
            var e = Entry == null ? new DomainEntry() : g.Entries.FirstOrDefault(x => x.Id == Entry.Id);
            if (e == null) return;
            (e.Hostname, e.Type, e.RecordName, e.Domain) = (fqdn, form.Type, record, zone);
            if (Entry == null) g.Entries.Add(e);
        });
        Notice = $"Record {fqdn} ({form.Type}) saved.";
        if (next) return RedirectToPage("Record", new { group = Group.Id });
        return Entry == null ? ToGroup() : RedirectToPage("Record", new { group = Group.Id, entry = Entry.Id });
    }

    public IActionResult OnPostDelete(string? group, string? entry)
    {
        if (Load(group, entry) is { } away) return away;
        if (Entry == null) return ToGroup();
        _config.Mutate(c =>
        {
            c.Domains.FirstOrDefault(x => x.Id == Group.Id)?.Entries.RemoveAll(e => e.Id == Entry.Id);
            c.Rules.RemoveAll(r => r.DomainEntryId == Entry.Id);
        });
        Notice = $"Record {Entry.Display} deleted.";
        return ToGroup();
    }
}
