using Matddns.Controls;
using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Domains;

public class IndexModel : PageModel
{
    private const int PageSize = 15;
    private static readonly StringComparison Ic = StringComparison.OrdinalIgnoreCase;
    private static readonly string[] SortKeys = ["name", "provider", "records"];

    private readonly ConfigService _config;
    private readonly HistoryService _history;
    public IndexModel(ConfigService config, HistoryService history)
    {
        _config = config;
        _history = history;
    }

    public ListView<DomainGroup> List { get; private set; } = default!;

    /// <summary>The rules with their state: that of a record by the id of its entry, the dynamic ones as rows of their own.</summary>
    public ILookup<string, RuleView> RuleOf { get; private set; } = default!;
    public IReadOnlyList<RuleView> DynamicRules { get; private set; } = [];

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public void OnGet()
    {
        var cfg = _config.Current;
        var rules = RuleView.All(cfg, _history);
        RuleOf = rules.Where(v => !v.Rule.Dynamic).ToLookup(v => v.Rule.DomainEntryId);
        DynamicRules = rules.Where(v => v.Rule.Dynamic).ToList();
        var all = cfg.Domains;
        var q = ListQuery.Text(Request, "q");
        var provider = Enum.TryParse<DomainKind>(ListQuery.Text(Request, "provider"), out var kindValue) ? kindValue.ToString() : null;
        var sort = ListQuery.Text(Request, "sort") is { } s && SortKeys.Contains(s) ? s : "name";
        var descending = ListQuery.Descending(Request, defaultDescending: false);

        IEnumerable<DomainGroup> query = all;
        if (provider is not null) query = query.Where(g => g.Kind.ToString() == provider);
        if (q is not null)
        {
            query = query.Where(g => g.Name.Contains(q, Ic) || Labels.Provider(g).Contains(q, Ic)
                || g.Entries.Any(e => e.Hostname.Contains(q, Ic))
                || DynamicRules.Any(v => v.Rule.DomainGroupId == g.Id && v.Name.Contains(q, Ic)));
        }

        query = sort switch
        {
            "provider" => Order(query, Labels.Provider, descending),
            "records" => Order(query, g => g.Entries.Count, descending),
            _ => Order(query, g => g.Name.ToLowerInvariant(), descending),
        };

        var list = query.ToList();
        var toolbar = new ToolbarModel
        {
            Id = "domains",
            Action = "/Domains",
            Label = "Domain groups",
            Search = q,
            SearchPlaceholder = "Search groups and records",
            SearchField = true,
            Filters = [new FilterField("provider", "Provider", Enum.GetValues<DomainKind>().Select(k => new FilterOption(k.ToString(), Labels.Domain(k))).OrderBy(o => o.Label).ToList(), provider)],
            SortOptions = [new("name", "Name"), new("provider", "Provider"), new("records", "Number of records")],
            Sort = sort,
            Descending = descending,
            DefaultSort = "name",
            Total = all.Count,
            Matching = list.Count,
            Noun = all.Count == 1 ? "group" : "groups",
        };

        var (items, pager) = ListQuery.Slice(list, Request, PageSize, toolbar.UrlWithPage);
        List = new ListView<DomainGroup> { Items = items, Toolbar = toolbar, Pager = pager };
    }

    private static IEnumerable<DomainGroup> Order<TKey>(IEnumerable<DomainGroup> source, Func<DomainGroup, TKey> key, bool descending)
        => descending ? source.OrderByDescending(key) : source.OrderBy(key);
}
