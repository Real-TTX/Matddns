using Matddns.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages;

[AllowAnonymous] // reachable without login; the handler enforces the AnonymousDashboard setting
public class IndexModel : PageModel
{
    private readonly StatusService _status;
    private readonly ConfigService _config;
    private readonly UpdaterService _updater;
    private readonly LogService _log;
    private readonly IHostApplicationLifetime _lifetime;

    private readonly HistoryService _history;

    public IndexModel(StatusService status, ConfigService config, UpdaterService updater, LogService log, HistoryService history, IHostApplicationLifetime lifetime)
    {
        _status = status;
        _config = config;
        _updater = updater;
        _log = log;
        _history = history;
        _lifetime = lifetime;
    }

    /// <summary>The newest IP changes, newest first.</summary>
    public IReadOnlyList<IpChange> Changes { get; private set; } = [];

    public StatusSnapshot Snapshot { get; private set; } = new();

    /// <summary>The addresses that are written now and where they come from.</summary>
    public OverviewStatus Overview { get; private set; } = new(null, null, null, 0, 0, 0, null, null);

    public bool SignedIn => User.Identity?.IsAuthenticated == true;

    public bool HistoryEnabled { get; private set; }

    public bool LogEnabled { get; private set; }

    /// <summary>How far the set-up is: sources, domain groups and rules (dynamic ones included).</summary>
    public (int Sources, int Domains, int Rules) Setup { get; private set; }

    /// <summary>Nothing is written yet because a part of the set-up is missing: the page shows the way through it instead of empty lists.</summary>
    public bool NeedsSetup => Setup.Sources == 0 || Setup.Domains == 0 || Setup.Rules == 0;

    public IReadOnlyList<RuleStatus> Problems => Snapshot.RuleList.Where(r => r.Issue).ToList();

    public IActionResult OnGet()
    {
        if (!SignedIn && !_config.Read(c => c.Settings.AnonymousDashboard))
            return RedirectToPage("/Login");
        Snapshot = _status.Build(0);
        Overview = _status.Overview();
        Changes = _history.All().Take(6).ToList();
        (HistoryEnabled, LogEnabled, Setup) = _config.Read(c => (c.Settings.HistoryEnabled, c.Settings.LogEnabled, (c.Sources.Count, c.Domains.Count, c.Rules.Count)));
        return Page();
    }

    /// <summary>
    /// Update now: one pass over every source and rule, as <c>POST /api/v1/run</c> does. Started here and answered at once (a pass can take longer than a
    /// page waits); the dashboard shows the result as it comes in.
    /// </summary>
    public IActionResult OnPostRunNow()
    {
        if (!SignedIn) return RedirectToPage("/Login");

        _log.Log(Services.LogLevel.Info, "updater", $"update now by {User.Identity?.Name}");
        var stopping = _lifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            try { await _updater.RunNowAsync(stopping); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) { _log.Log(Services.LogLevel.Error, "updater", $"update now: {ex.Message}"); }
        }, CancellationToken.None);

        TempData["Notice"] = "Every source and record is checked now.";
        return RedirectToPage();
    }

    /// <summary>The state of a record as a tone: ok, error, warn (pending) or none (disabled).</summary>
    public static string StateOf(RuleStatus r) => !r.Enabled ? "none" : r.Issue ? "err" : r.Ok ? "ok" : "warn";

    public static string StateText(RuleStatus r) => !r.Enabled ? "Disabled" : r.Issue ? "Problem" : r.Ok ? "In sync" : "Pending";

    /// <summary>The words of a failed result without its prefix ("err: 401 unauthorized" → "401 unauthorized").</summary>
    public static string Reason(RuleStatus r) => r.LastResult switch
    {
        null => "",
        "no source" => "No source has a usable address.",
        "target missing" => "The record no longer exists.",
        var s when s.StartsWith("err: ", StringComparison.Ordinal) => s[5..],
        var s when s.StartsWith("error: ", StringComparison.Ordinal) => s[7..],
        var s => s,
    };
}
