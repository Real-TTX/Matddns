using Matddns.Models;
using Matddns.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages;

public class SystemModel : PageModel
{
    /// <summary>The tabs of the page: the id (also <c>?tab=</c>, so a form comes back to its tab) and the title.</summary>
    public static readonly (string Id, string Title)[] Tabs =
    [
        ("general", "General"), ("log", "Log"), ("region", "Region block"), ("notifications", "Notifications"), ("backup", "Backup"), ("connections", "Connections"), ("api", "API"),
    ];

    private readonly SettingsService _settings;
    private readonly LogService _log;
    private readonly HistoryService _history;
    private readonly ConfigService _config;
    private readonly NotificationService _notify;
    private readonly GeoIpService _geo;
    private readonly RegionGuard _guard;

    public SystemModel(SettingsService settings, LogService log, HistoryService history, ConfigService config, NotificationService notify, GeoIpService geo, RegionGuard guard)
    {
        _settings = settings;
        _log = log;
        _history = history;
        _config = config;
        _notify = notify;
        _geo = geo;
        _guard = guard;
    }

    public string Tab { get; private set; } = "general";
    public GeneralSettings General { get; private set; } = new(Services.LogLevel.Info, 14, "", false);
    public List<TimeZoneInfo> Zones { get; private set; } = new();
    public long LogFileBytes { get; private set; }
    public int HistoryCount { get; private set; }
    public NotificationSettings Notifications { get; private set; } = new();

    /// <summary>The mail settings in force (with MatSMTP its values), the password emptied: what the form shows.</summary>
    public MailSettings Mail { get; private set; } = new();
    public bool HasMailPassword { get; private set; }

    /// <summary>True when the mail goes through MatSMTP: the server fields are shown disabled and nothing is saved for them.</summary>
    public bool MailFixed => _notify.MailThroughMatSmtp;

    /// <summary>The sentence that says where the mail goes when <see cref="MailFixed"/>.</summary>
    public string? MailFixedText => _notify.MatSmtpText("en");

    public RegionBlockSettings Region { get; private set; } = new();

    /// <summary>The country database: its file, whether it is one of one's own, whether it opens, when it was built, what went wrong.</summary>
    public (string Path, bool External, bool Available, DateTime? Built, string? Type, string? Error) Database { get; private set; }

    /// <summary>The address of the person looking and what the region block, as saved, makes of it.</summary>
    public (string? Address, RegionVerdict? Verdict) Caller { get; private set; }

    public (long Total, IReadOnlyList<(string Country, long Count)> Top) Blocked { get; private set; } = (0, []);

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public void OnGet(string? tab)
    {
        Tab = Tabs.Any(t => t.Id == tab) ? tab! : "general";
        General = _settings.Get();
        Zones = TimeZoneInfo.GetSystemTimeZones().OrderBy(z => z.Id, StringComparer.Ordinal).ToList();
        LogFileBytes = _log.LogFileBytes();
        HistoryCount = _history.Count;
        Notifications = _settings.GetNotifications();
        // With MatSMTP the form shows its server, port, security, user and sender (never the password); the stored ones stay stored.
        Mail = _notify.EffectiveMail();
        HasMailPassword = !string.IsNullOrEmpty(Mail.Password);
        Mail.Password = "";

        Region = _settings.GetRegionBlock();
        // the database is only opened (and only asked) while the region block is on: it costs nothing otherwise
        var open = Region.Enabled && _geo.IsAvailable;
        Database = (_geo.FilePath, _geo.External, open, open ? _geo.BuildDate : null, open ? _geo.DatabaseType : null, Region.Enabled ? _geo.Error : null);
        var address = HttpContext.Connection.RemoteIpAddress;
        Caller = ((address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address)?.ToString(), Region.Enabled && Region.Countries.Count > 0 ? _guard.Check(address, Region) : null);
        Blocked = _guard.Blocked();
    }

    /// <summary>Only the scheme and the host of a URL that may carry a token (<c>https://ntfy.sh/…</c>).</summary>
    public static string UrlHint(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Host}/…" : "set";

    private string Who => User.Identity?.Name ?? "?";

    // The same checks and the same entry in the log as a change through the platform API (/api/configure).
    public IActionResult OnPost(string? TimeZone, bool AnonymousDashboard)
    {
        var problems = _settings.Change(new GeneralSettingsChange(TimeZone: TimeZone ?? "", AnonymousDashboard: AnonymousDashboard), Who);
        if (problems.Count > 0) Error = string.Join(" ", problems.Values);
        else Notice = "Settings saved.";
        return RedirectToPage();
    }

    public IActionResult OnPostLog(bool LogEnabled, Services.LogLevel MinLogLevel, int LogRetentionDays, bool LiveLogEnabled, bool HistoryEnabled)
    {
        var problems = _settings.Change(new GeneralSettingsChange(MinLogLevel, LogRetentionDays, null, null, LogEnabled, LiveLogEnabled, HistoryEnabled), Who);
        if (problems.Count > 0) Error = string.Join(" ", problems.Values);
        else Notice = "Log settings saved.";
        return RedirectToPage(new { tab = "log" });
    }

    public IActionResult OnPostClear()
    {
        _log.Clear();
        _log.Log(Services.LogLevel.Info, "settings", $"log cleared by {Who}");
        Notice = "Log cleared.";
        return RedirectToPage(new { tab = "log" });
    }

    public IActionResult OnPostClearHistory()
    {
        _history.Clear();
        _log.Log(Services.LogLevel.Info, "settings", $"history of IP changes cleared by {Who}");
        Notice = "History cleared.";
        return RedirectToPage(new { tab = "log" });
    }

    public IActionResult OnPostRegion(bool Enabled, RegionMode Mode, string? Countries, bool Updates, bool Pages, bool Apis)
    {
        var problems = _settings.ChangeRegionBlock(new RegionBlockChange(Enabled, Mode, Countries, Updates, Pages, Apis), Who, HttpContext.Connection.RemoteIpAddress, _guard.Check);
        if (problems.Count > 0) Error = string.Join(" ", problems.Values);
        else Notice = Enabled && !_geo.External && !_geo.IsAvailable ? "Region block saved. The country database is downloaded now." : "Region block saved.";
        return RedirectToPage(new { tab = "region" });
    }

    /// <summary>Downloads the country database now (it is fetched by itself once a month while the region block is on).</summary>
    public async Task<IActionResult> OnPostDownloadAsync(CancellationToken ct)
    {
        var problem = await _geo.DownloadAsync(ct);
        if (problem != null)
        {
            Error = problem;
            _log.Log(Services.LogLevel.Error, "region", problem);
        }
        else
        {
            Notice = $"Country database updated: built {_geo.BuildDate:yyyy-MM-dd}.";
            _log.Log(Services.LogLevel.Info, "region", $"country database downloaded by {Who} ({_geo.DatabaseType}, built {_geo.BuildDate:yyyy-MM-dd})");
        }
        return RedirectToPage(new { tab = "region" });
    }

    /// <summary>Downloads the configuration (sources, domains, rules, settings with their credentials; no accounts).</summary>
    public IActionResult OnGetExport()
    {
        _log.Log(Services.LogLevel.Info, "settings", $"configuration exported by {Who}");
        var bytes = System.Text.Encoding.UTF8.GetBytes(_config.ExportJson());
        return File(bytes, "application/json", $"matddns-{DateTime.UtcNow:yyyy-MM-dd}.json");
    }

    /// <summary>The largest file an import takes.</summary>
    public const int MaxImportBytes = 5 * 1024 * 1024;

    public async Task<IActionResult> OnPostImportAsync(IFormFile? file, CancellationToken ct)
    {
        if (file == null || file.Length == 0) { Error = "Choose a file."; return RedirectToPage(new { tab = "backup" }); }
        if (file.Length > MaxImportBytes) { Error = "The file is larger than 5 MB."; return RedirectToPage(new { tab = "backup" }); }

        using var reader = new StreamReader(file.OpenReadStream());
        var json = await reader.ReadToEndAsync(ct);
        try
        {
            var r = _config.Import(json);
            _log.Log(Services.LogLevel.Info, "settings", $"configuration imported by {Who}: {r.Sources} sources, {r.Domains} domain groups, {r.Rules} rules");
            Notice = $"Restored {r.Sources} sources, {r.Domains} domain groups and {r.Rules} rules.";
        }
        catch (FormatException ex) { Error = ex.Message; }
        return RedirectToPage(new { tab = "backup" });
    }

    public IActionResult OnPostNotifications(NotificationForm form)
    {
        if (SaveNotifications(form) is { } problem) Error = problem;
        else Notice = "Notifications saved.";
        return RedirectToPage(new { tab = "notifications" });
    }

    public async Task<IActionResult> OnPostTestNotificationsAsync(NotificationForm form, CancellationToken ct)
    {
        if (SaveNotifications(form) is { } problem) { Error = problem; return RedirectToPage(new { tab = "notifications" }); }
        if (!form.MailEnabled && !form.WebhookEnabled) { Error = "Switch on e-mail or the webhook first."; return RedirectToPage(new { tab = "notifications" }); }

        var failed = await _notify.SendAsync(new Notification(NotificationKind.Test, "test message",
            $"This is a test of the notifications of Matddns, sent by {Who}."), ct);
        if (failed.Count > 0) Error = "Notifications saved, but the test failed. " + string.Join(" ", failed);
        else Notice = "Notifications saved. The test message was sent.";
        return RedirectToPage(new { tab = "notifications" });
    }

    /// <summary>
    /// Checks and saves the form (<see cref="SettingsService.ChangeNotifications"/>, the same as <c>/api/configure</c>); answers the problem (nothing saved) or null.
    /// An empty password or URL keeps the stored one. With MatSMTP the server fields are disabled in the form and not taken from it at all.
    /// </summary>
    private string? SaveNotifications(NotificationForm f)
    {
        var server = !_settings.MailFixed;
        var change = new NotificationSettingsChange(
            OnChange: f.OnChange,
            OnFailure: f.OnFailure,
            OnSource: f.OnSource,
            MailEnabled: f.MailEnabled,
            MailHost: server ? f.MailHost ?? "" : null,
            MailPort: server ? f.MailPort : null,
            MailTls: server ? f.MailTls : null,
            MailUsername: server ? f.MailUsername ?? "" : null,
            MailPassword: server && !string.IsNullOrEmpty(f.MailPassword) ? f.MailPassword : null,
            MailFrom: server ? f.MailFrom ?? "" : null,
            MailTo: f.MailTo ?? "",
            WebhookEnabled: f.WebhookEnabled,
            WebhookUrl: string.IsNullOrWhiteSpace(f.WebhookUrl) ? null : f.WebhookUrl,
            WebhookFormat: f.WebhookFormat);
        var problems = _settings.ChangeNotifications(change, Who);
        return problems.Count == 0 ? null : string.Join(" ", problems.Values.Distinct());
    }

    public sealed class NotificationForm
    {
        public bool OnChange { get; set; }
        public bool OnFailure { get; set; }
        public bool OnSource { get; set; }
        public bool MailEnabled { get; set; }
        public string? MailHost { get; set; }
        public int MailPort { get; set; } = 587;
        public MailTls MailTls { get; set; } = MailTls.StartTls;
        public string? MailUsername { get; set; }
        public string? MailPassword { get; set; }
        public string? MailFrom { get; set; }
        public string? MailTo { get; set; }
        public bool WebhookEnabled { get; set; }
        public string? WebhookUrl { get; set; }
        public WebhookFormat WebhookFormat { get; set; } = WebhookFormat.Json;
    }
}
