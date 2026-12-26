using Matddns.Controls;
using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Rules;

public class IndexModel : PageModel
{
    private const int PageSize = 15;
    private static readonly StringComparison Ic = StringComparison.OrdinalIgnoreCase;
    private static readonly string[] SortKeys = ["status", "record", "changed"];

    private readonly ConfigService _config;
    private readonly HistoryService _history;
    public IndexModel(ConfigService config, HistoryService history)
    {
        _config = config;
        _history = history;
    }

    public ListView<RuleView> List { get; private set; } = default!;

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public void OnGet()
    {
        var cfg = _config.Current;
        var all = RuleView.All(cfg, _history); // by state, then by name
        var q = ListQuery.Text(Request, "q");
        var status = ListQuery.Text(Request, "status") is { } wanted ? (wanted == "issue" ? "err" : wanted) : null; // "issue": its old name
        if (status is not null && !RuleView.States.Contains(status)) status = null;
        var sort = ListQuery.Text(Request, "sort") is { } s && SortKeys.Contains(s) ? s : "status";
        var descending = ListQuery.Descending(Request, defaultDescending: sort == "changed");

        IEnumerable<RuleView> query = all;
        if (status is not null) query = query.Where(v => v.State == status);
        if (q is not null) query = query.Where(v => SearchText(v, cfg).Contains(q, Ic));

        query = sort switch
        {
            "record" => Order(query, v => v.Name.ToLowerInvariant(), descending),
            "changed" => Order(query, v => v.Rule.LastChange ?? DateTime.MinValue, descending),
            _ => Order(query, v => v.Rank, descending),
        };

        var list = query.ToList();
        var toolbar = new ToolbarModel
        {
            Id = "rules",
            Action = "/Rules",
            Label = "Rules",
            Search = q,
            SearchPlaceholder = "Search rules",
            SearchField = true,
            Filters = [new FilterField("status", "Status", RuleView.States.Select(k => new FilterOption(k, RuleView.TextOf(k))).ToList(), status)],
            SortOptions = [new("status", "Status"), new("record", "Record"), new("changed", "Last change")],
            Sort = sort,
            Descending = descending,
            DefaultSort = "status",
            DefaultDescending = false,
            Total = all.Count,
            Matching = list.Count,
            Noun = all.Count == 1 ? "rule" : "rules",
        };

        var (items, pager) = ListQuery.Slice(list, Request, PageSize, toolbar.UrlWithPage);
        List = new ListView<RuleView> { Items = items, Toolbar = toolbar, Pager = pager };
    }

    private static string SearchText(RuleView v, AppConfig config)
    {
        var group = config.Domains.FirstOrDefault(d => d.Id == v.Rule.DomainGroupId)?.Name;
        var sources = config.Sources.Where(s => s.Id == v.Rule.DynamicSourceId || s.Entries.Any(e => v.Rule.SourceEntryIdsInOrder.Contains(e.Id)))
            .SelectMany(s => s.Entries.Select(e => e.Label).Prepend(s.Name));
        return $"{v.FullName} {group} {string.Join(' ', sources)} {v.Address} {v.Wanted} {v.StateText}";
    }

    private static IEnumerable<RuleView> Order<TKey>(IEnumerable<RuleView> source, Func<RuleView, TKey> key, bool descending)
        => descending ? source.OrderByDescending(key) : source.OrderBy(key);
}
