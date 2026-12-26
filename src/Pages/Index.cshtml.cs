using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages;

[AllowAnonymous] // reachable without login; the handler enforces the AnonymousDashboard setting
public class IndexModel : PageModel
{
    /// <summary>The records the dashboard lists: every failing one, and others up to this many.</summary>
    private const int MaxRecords = 10;

    private readonly StatusService _status;
    private readonly ConfigService _config;
    private readonly UpdaterService _updater;
    private readonly LogService _log;
    private readonly HistoryService _history;
    private readonly SourceAttempts _attempts;
    private readonly AuthService _auth;
    private readonly IHostApplicationLifetime _lifetime;

    public IndexModel(StatusService status, ConfigService config, UpdaterService updater, LogService log, HistoryService history, SourceAttempts attempts,
        AuthService auth, IHostApplicationLifetime lifetime)
    {
        _status = status;
        _config = config;
        _updater = updater;
        _log = log;
        _history = history;
        _attempts = attempts;
        _auth = auth;
        _lifetime = lifetime;
    }

    /// <summary>Something that needs a look: a rule or a source that fails, why, and the page where it is fixed.</summary>
    public sealed record Problem(string Title, string? Type, string Text, string Href, string Icon);

    /// <summary>One entry of a source, or a source that has none yet.</summary>
    public sealed record SourceRow(string Name, string Kind, string State, string? Addresses, DateTime? LastCheck, string Href);

    /// <summary>One step of the set-up.</summary>
    public sealed record Step(bool Done, string Icon, string Title, string Text, FirstItem Action);

    /// <summary>The newest IP changes, newest first.</summary>
    public IReadOnlyList<IpChange> Changes { get; private set; } = [];

    public StatusSnapshot Snapshot { get; private set; } = new();

    /// <summary>The addresses that are written now and where they come from.</summary>
    public OverviewStatus Overview { get; private set; } = new(null, null, null, 0, 0, 0, null, null);

    /// <summary>The configuration the page was built from.</summary>
    public AppConfig Config { get; private set; } = new();

    public IReadOnlyList<Problem> Problems { get; private set; } = [];

    /// <summary>The records that are shown, the failing ones first; <see cref="RecordCount"/> is how many there are.</summary>
    public IReadOnlyList<RuleView> Records { get; private set; } = [];

    public int RecordCount { get; private set; }

    /// <summary>Records of the domain groups that no rule keeps up to date.</summary>
    public int RecordsWithoutRule { get; private set; }

    public IReadOnlyList<SourceRow> Sources { get; private set; } = [];

    public bool SignedIn => User.Identity?.IsAuthenticated == true;

    /// <summary>The signed-in account still has the password of a fresh install.</summary>
    public bool DefaultPassword { get; private set; }

    /// <summary>The steps of the set-up while there is no rule (nothing can be written before). Else null.</summary>
    public IReadOnlyList<Step>? Setup { get; private set; }

    /// <summary>
    /// Nothing is set up yet: the page shows only the steps. With a source it shows that too, because an instance can do without rules (it only
    /// serves its sources to another Matddns) and a source that fails has to be seen.
    /// </summary>
    public bool SetupOnly => Setup != null && Config.Sources.Count == 0;

    public IActionResult OnGet()
    {
        var cfg = Config = _config.Current;
        if (!SignedIn && !cfg.Settings.AnonymousDashboard)
            return RedirectToPage("/Login");

        DefaultPassword = SignedIn && cfg.Users.FirstOrDefault(u => u.Username.Equals(User.Identity!.Name, StringComparison.OrdinalIgnoreCase)) is { } me && _auth.HasDefaultPassword(me);
        if (cfg.Rules.Count == 0) Setup = StepsOf(cfg);
        if (SetupOnly) return Page();

        Snapshot = _status.Build(0);
        Overview = _status.Overview();
        Changes = _history.All().Take(6).ToList();

        var rules = RuleView.All(cfg, _history);
        var records = rules.Where(v => !v.Rule.Dynamic).ToList();
        RecordCount = records.Count;
        Records = records.Take(Math.Max(MaxRecords, records.Count(v => v.State == "err"))).ToList();
        var ruled = cfg.Rules.Select(r => r.DomainEntryId).ToHashSet();
        RecordsWithoutRule = cfg.Domains.SelectMany(d => d.Entries).Count(e => !ruled.Contains(e.Id));

        Sources = cfg.Sources.SelectMany(RowsOf).ToList();
        Problems = rules.Where(v => v.State == "err").Select(ProblemOf).Concat(cfg.Sources.SelectMany(ProblemsOf)).ToList();
        return Page();
    }

    private static Problem ProblemOf(RuleView v)
        => new(v.Name, v.Type, v.Reason ?? "", v.FixGroup != null ? $"/Domains/Edit?id={v.FixGroup.Id}" : v.Href, "route");

    private IEnumerable<Problem> ProblemsOf(SourceGroup g)
    {
        var href = $"/Sources/Edit?id={g.Id}";
        if (Labels.NeverAnswered(g, _attempts.Of(g.Id))) yield return new Problem(g.Name, null, Text(_attempts.Of(g.Id)!.LastError!), href, "network");
        foreach (var e in g.Entries.Where(e => e.LastError != null))
            yield return new Problem(Labels.SourceName(g, e), null, Text(e.LastError!), href, "network");

        // an error without a sentence of its own may name an address inside the network: only for people who are signed in
        string Text(string error) => Labels.SourceReason(error) is var reason && (SignedIn || reason != error) ? reason : "The source reports an error.";
    }

    private IEnumerable<SourceRow> RowsOf(SourceGroup g)
    {
        var href = $"/Sources/Edit?id={g.Id}";
        var kind = Labels.Source(g.Kind);
        if (g.Entries.Count == 0)
            yield return new SourceRow(g.Name, kind, Labels.State(g, _attempts.Of(g.Id)), null, _attempts.Of(g.Id)?.LastTry, href);
        foreach (var e in g.Entries)
        {
            var addresses = string.Join(" · ", new[] { e.CurrentIp, e.CurrentIpv6 }.Where(a => !string.IsNullOrEmpty(a)));
            yield return new SourceRow(Labels.SourceName(g, e), kind, Labels.State(e), addresses.Length > 0 ? addresses : null, e.LastChecked, href);
        }
    }

    private static IReadOnlyList<Step> StepsOf(AppConfig cfg)
    {
        var empty = cfg.Domains.FirstOrDefault(d => d.Entries.Count == 0);
        return
        [
            new(cfg.Sources.Count > 0, "network", "Add a source", "Where Matddns gets your address from.", FirstItem.Source),
            new(cfg.Domains.Any(d => d.Entries.Count > 0), "globe", "Add your domain", "The record that should follow it.",
                empty == null ? FirstItem.DomainGroup : FirstItem.RecordOf(empty.Id)),
            new(cfg.Rules.Count > 0, "route", "Add a rule", "Which source updates which record.", FirstItem.Rule),
        ];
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
}
