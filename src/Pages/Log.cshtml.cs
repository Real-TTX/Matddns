using Matddns.Controls;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages;

public class LogModel : PageModel
{
    private const int PageSize = 50;
    private static readonly StringComparison Ic = StringComparison.OrdinalIgnoreCase;

    private readonly LogService _log;
    private readonly ConfigService _config;

    public LogModel(LogService log, ConfigService config)
    {
        _log = log;
        _config = config;
    }

    public ListView<LogEntry> List { get; private set; } = default!;

    /// <summary>Settings → Log: whether entries are written at all.</summary>
    public bool LogEnabled { get; private set; }

    /// <summary>The table shows the newest entries without a search or a filter: the live feed puts new entries on top of it.</summary>
    public bool FollowsLive { get; private set; }

    public void OnGet()
    {
        LogEnabled = _log.Enabled;

        // "level" is a minimum: Warn shows warnings and errors. Without it everything that was recorded is shown.
        var level = Enum.TryParse<Services.LogLevel>(ListQuery.Text(Request, "level"), out var min) && min != Services.LogLevel.Debug ? min : (Services.LogLevel?)null;
        var q = ListQuery.Text(Request, "q");
        var descending = ListQuery.Descending(Request, defaultDescending: true); // newest first

        var all = _log.Recent(1000);
        IEnumerable<LogEntry> query = level is { } m ? all.Where(e => e.Level >= m) : all;
        if (q is not null) query = query.Where(e => e.Message.Contains(q, Ic) || e.Source.Contains(q, Ic));
        query = descending ? query.OrderByDescending(e => e.Timestamp) : query.OrderBy(e => e.Timestamp);

        var list = query.ToList();
        var toolbar = new ToolbarModel
        {
            Id = "log",
            Action = "/Log",
            Label = "Log",
            Search = q,
            SearchPlaceholder = "Search the log",
            SearchField = true,
            Filters =
            [
                new FilterField("level", "Level", [new("Info", "Info and above"), new("Update", "Update and above"), new("Warn", "Warn and above"), new("Error", "Error only")], level?.ToString()),
            ],
            SortOptions = [new("time", "Time")],
            Sort = "time",
            Descending = descending,
            DefaultSort = "time",
            DefaultDescending = true,
            Total = all.Count,
            Matching = list.Count,
            Noun = all.Count == 1 ? "entry" : "entries",
        };

        var (items, pager) = ListQuery.Slice(list, Request, PageSize, toolbar.UrlWithPage);
        List = new ListView<LogEntry> { Items = items, Toolbar = toolbar, Pager = pager };
        FollowsLive = LogEnabled && level is null && q is null && descending && ListQuery.Page(Request) <= 1;
        if (LogEnabled && _config.Read(c => c.Settings.LiveLogEnabled)) ViewData["Live"] = "log";
    }

    /// <summary>An entry as the table shows it.</summary>
    public LogLine Line(LogEntry entry) => LogLine.Of(entry, _config.Current);

    public static string LevelPill(Services.LogLevel level) => level switch
    {
        Services.LogLevel.Error => "mat-pill mat-pill--error",
        Services.LogLevel.Warn => "mat-pill mat-pill--warn",
        Services.LogLevel.Update => "mat-pill mat-pill--accent",
        Services.LogLevel.Info => "mat-pill mat-pill--info",
        _ => "mat-pill mat-pill--plain",
    };
}
