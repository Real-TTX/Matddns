using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Rules;

public class EditModel : PageModel
{
    private readonly ConfigService _config;
    private readonly HistoryService _history;
    public EditModel(ConfigService config, HistoryService history)
    {
        _config = config;
        _history = history;
    }

    /// <summary>The fields of the page as they are posted; shown again when a value was refused, so nothing typed is lost.</summary>
    public sealed class RuleForm
    {
        public string? Id { get; set; }

        /// <summary>The record: "group:entry".</summary>
        public string? DomainEntryRef { get; set; }

        /// <summary>The sources from the first to the last choice, and beside each the target it sets in a CNAME record.</summary>
        public string?[]? SourceEntryIdsInOrder { get; set; }
        public string?[]? CnameTargets { get; set; }

        public bool ValidatePing { get; set; }
        public bool ValidateTcp { get; set; }
        public int? ValidationPort { get; set; }
        public int? IntervalSeconds { get; set; }
        public bool OnChange { get; set; }
        public bool Enabled { get; set; }
    }

    /// <summary>A record that can be chosen; <paramref name="Taken"/>: another rule keeps it already.</summary>
    public sealed record RecordOption(string Ref, string Name, DnsRecordType Type, bool Taken);

    /// <summary>An entry of a source as the list and the select name it.</summary>
    public sealed record SourceOption(string Id, string Name, string? Ipv4, string? Ipv6);

    /// <summary>One line of the failover order. <paramref name="Field"/> is the id of its target field.</summary>
    public sealed record SourceLine(SourceOption Source, string Target, string Field);

    public Rule? RuleItem { get; private set; }
    public bool IsNew => RuleItem == null;
    public RuleForm Form { get; private set; } = new() { IntervalSeconds = 300, ValidationPort = 443, OnChange = true, Enabled = true };

    public IReadOnlyList<RecordOption> Records { get; private set; } = [];
    public IReadOnlyList<SourceOption> Sources { get; private set; } = [];
    public IReadOnlyList<SourceLine> Lines { get; private set; } = [];

    /// <summary>The type of the chosen record: a CNAME sets a name per source, the others the address of the source.</summary>
    public DnsRecordType RecordType => Records.FirstOrDefault(r => r.Ref == Form.DomainEntryRef)?.Type ?? DnsRecordType.A;

    /// <summary>The state of the rule as every page tells it; null for a new one.</summary>
    public RuleView? View { get; private set; }

    /// <summary>The latest changes of the record of this rule, newest first.</summary>
    public IReadOnlyList<IpChange> History { get; private set; } = [];

    /// <summary>For the names of the sources in the history.</summary>
    public AppConfig Config => _config.Current;

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    /// <summary>What has to exist before a rule can be made (only the first missing part), or null.</summary>
    public FirstItem? Missing
    {
        get
        {
            if (!IsNew) return null;
            var groups = Config.Domains;
            if (groups.Count == 0) return FirstItem.DomainGroup with { Title = "No records yet", Text = "A rule needs a record." };
            if (Records.Count == 0) return FirstItem.RecordOf(groups[0].Id);
            if (Config.Sources.Count == 0) return FirstItem.Source with { Text = "A rule needs a source." };
            if (Records.All(r => r.Taken)) return FirstItem.RecordOf(groups[0].Id) with { Title = "Every record has a rule", Text = "A new rule needs another record." };
            return null;
        }
    }

    public IActionResult OnGet(string? id, string? record)
    {
        if (!string.IsNullOrEmpty(id))
        {
            RuleItem = Find(id);
            if (RuleItem == null) return Config.Rules.Any(r => r.Id == id) ? RedirectToPage("Dynamic", new { id }) : Unknown();
            Form = new RuleForm
            {
                Id = RuleItem.Id,
                DomainEntryRef = Ref(RuleItem.DomainGroupId, RuleItem.DomainEntryId),
                SourceEntryIdsInOrder = RuleItem.SourceEntryIdsInOrder.ToArray(),
                CnameTargets = RuleItem.CnameTargets.ToArray(),
                ValidatePing = RuleItem.ValidatePing,
                ValidateTcp = RuleItem.ValidateTcp,
                ValidationPort = RuleItem.ValidationPort,
                IntervalSeconds = RuleItem.IntervalSeconds,
                OnChange = RuleItem.OnChange,
                Enabled = RuleItem.Enabled,
            };
        }
        Load();
        if (IsNew)
        {
            // the record the link names, or the only one that is left
            var free = Records.Where(r => !r.Taken).ToList();
            Form.DomainEntryRef = free.FirstOrDefault(r => r.Ref == record)?.Ref ?? (free.Count == 1 ? free[0].Ref : null);
        }
        return Page();
    }

    private Rule? Find(string? id) => _config.Current.Rules.FirstOrDefault(r => r.Id == id && !r.Dynamic);

    private IActionResult Unknown()
    {
        Error = "Rule not found.";
        return RedirectToPage("Index");
    }

    private static string Ref(string groupId, string entryId) => $"{groupId}:{entryId}";

    // What the page offers and shows around the form.
    private void Load()
    {
        var cfg = _config.Current;
        var taken = cfg.Rules.Where(r => !r.Dynamic && r.Id != RuleItem?.Id).Select(r => Ref(r.DomainGroupId, r.DomainEntryId)).ToHashSet();
        Records = cfg.Domains
            .SelectMany(d => d.Entries.Select(e => new RecordOption(Ref(d.Id, e.Id), $"{e.Display} · {d.Name}", e.Type, taken.Contains(Ref(d.Id, e.Id)))))
            .OrderBy(r => r.Taken).ToList();
        Sources = cfg.Sources.SelectMany(g => g.Entries.Select(e => new SourceOption(e.Id, Labels.SourceName(g, e), e.CurrentIp, e.CurrentIpv6))).ToList();
        Lines = Order(Form).Select((line, i) => new SourceLine(Sources.FirstOrDefault(s => s.Id == line.Id) ?? new SourceOption(line.Id, "Deleted source", null, null), line.Target, TargetField(i))).ToList();
        if (RuleItem != null)
        {
            View = RuleView.Of(RuleItem, cfg, _history);
            if (RuleView.EntryOf(RuleItem, cfg) is { } entry) History = _history.Of(entry.Hostname, entry.Type.ToString());
        }
    }

    private static string TargetField(int index) => $"target-{index}";

    // The posted lists as pairs: each source once, with its target (an empty field is posted too, so both lists have the same length).
    private static List<(string Id, string Target)> Order(RuleForm form)
        => (form.SourceEntryIdsInOrder ?? [])
            .Select((id, i) => (Id: id ?? "", Target: (form.CnameTargets?.ElementAtOrDefault(i) ?? "").Trim().TrimEnd('.')))
            .Where(line => line.Id.Length > 0)
            .DistinctBy(line => line.Id)
            .ToList();

    public IActionResult OnPostCreate(RuleForm form) => Store(form, null);

    public IActionResult OnPostSave(RuleForm form)
    {
        var rule = Find(form.Id);
        return rule == null ? Unknown() : Store(form, rule);
    }

    private IActionResult Store(RuleForm form, Rule? stored)
    {
        RuleItem = stored;
        Form = form;
        Load();

        var record = Records.FirstOrDefault(r => r.Ref == form.DomainEntryRef);
        // a rule that shares its record already (the management API allows it) can still be saved
        var unchanged = stored != null && form.DomainEntryRef == Ref(stored.DomainGroupId, stored.DomainEntryId);
        if (record == null) ModelState.AddModelError(nameof(form.DomainEntryRef), "Please select a record.");
        else if (record.Taken && !unchanged) ModelState.AddModelError(nameof(form.DomainEntryRef), "This record already has a rule.");

        var order = Order(form);
        if (order.Count == 0) ModelState.AddModelError("AddSource", "Please add a source.");
        if (record?.Type == DnsRecordType.CNAME)
        {
            for (var i = 0; i < order.Count; i++)
                if (!InputCheck.IsHostname(order[i].Target)) ModelState.AddModelError(TargetField(i), "Please enter the target, for example target.example.com.");
        }
        if (form.IntervalSeconds is < 0 or > 0 and < 15) ModelState.AddModelError(nameof(form.IntervalSeconds), "Please enter at least 15 seconds, or 0.");
        if (form.ValidateTcp && form.ValidationPort is not (>= 1 and <= 65535)) ModelState.AddModelError(nameof(form.ValidationPort), "Please enter a port from 1 to 65535.");
        if (!ModelState.IsValid) return Page();

        var id = stored?.Id ?? "";
        _config.Mutate(c =>
        {
            var r = stored == null ? new Rule() : c.Rules.FirstOrDefault(x => x.Id == stored.Id);
            if (r == null) return;
            if (stored == null) { c.Rules.Add(r); id = r.Id; }
            var parts = form.DomainEntryRef!.Split(':', 2);
            (r.DomainGroupId, r.DomainEntryId) = (parts[0], parts[1]);
            r.SourceEntryIdsInOrder = order.Select(line => line.Id).ToList();
            r.CnameTargets = order.Select(line => line.Target).ToList();
            r.ValidatePing = form.ValidatePing;
            r.ValidateTcp = form.ValidateTcp;
            if (form.ValidationPort is >= 1 and <= 65535) r.ValidationPort = form.ValidationPort.Value;
            r.OnChange = form.OnChange;
            r.IntervalSeconds = form.IntervalSeconds ?? 0;
            // ping/TCP failover needs a periodic re-check (a recovered source keeps its IP), so force a minimum interval
            r.NormalizeTriggers();
            r.Enabled = form.Enabled;
            r.FailCount = 0; // a changed rule starts again at the shortest wait
        });
        Notice = $"Rule {NameOf(id)} saved.";
        return RedirectToPage("Edit", new { id });
    }

    public IActionResult OnPostDelete(string Id)
    {
        var name = NameOf(Id);
        _config.Mutate(c => c.Rules.RemoveAll(r => r.Id == Id));
        Notice = $"Rule {name} deleted.";
        return RedirectToPage("Index");
    }

    // What the messages call the rule: its record.
    private string NameOf(string id) => _config.Read(c => c.Rules.FirstOrDefault(r => r.Id == id) is { } rule ? RuleView.NameOf(rule, c) : "");

    public IActionResult OnPostRunNow(string Id)
    {
        _config.Mutate(c =>
        {
            var r = c.Rules.FirstOrDefault(x => x.Id == Id);
            if (r != null)
            {
                r.LastRun = null;
                r.LastValue = null;
                r.LastUsedSourceId = null;
                r.LastResult = null;
                r.FailCount = 0;
            }
        });
        Notice = $"Rule {NameOf(Id)} runs in a few seconds.";
        return RedirectToPage("Edit", new { id = Id });
    }
}
