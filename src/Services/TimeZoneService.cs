using System.Globalization;
using Microsoft.AspNetCore.Html;

namespace Matddns.Services;

/// <summary>
/// The times of the pages, in the configured time zone. Without one they are written in UTC and matddns.js shows them in the zone of the browser
/// (<c>data-times="browser"</c> on the page). Files and APIs stay in UTC.
/// </summary>
public class TimeZoneService
{
    private const string Minutes = "yyyy-MM-dd HH:mm";
    private const string Seconds = "yyyy-MM-dd HH:mm:ss";

    private readonly ConfigService _config;
    private string? _cachedId;
    private TimeZoneInfo _cachedZone = TimeZoneInfo.Utc;

    public TimeZoneService(ConfigService config) => _config = config;

    /// <summary>No time zone is set: the browser shows the times in its own.</summary>
    public bool OfBrowser => string.IsNullOrWhiteSpace(_config.Read(c => c.Settings.TimeZone));

    public TimeZoneInfo Zone()
    {
        var id = _config.Read(c => c.Settings.TimeZone) ?? "";
        if (id != _cachedId)
        {
            TimeZoneInfo zone;
            try { zone = string.IsNullOrWhiteSpace(id) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { zone = TimeZoneInfo.Utc; }
            _cachedZone = zone; // publish the value before the key, so a concurrent reader never pairs a new id with the old zone
            _cachedId = id;
        }
        return _cachedZone;
    }

    public DateTime ToLocal(DateTime utc)
    {
        var u = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(u, Zone());
    }

    /// <summary>Formats a UTC timestamp in the configured zone; null -> "–".</summary>
    public string Format(DateTime? utc, string fmt = Seconds)
        => utc == null ? "–" : ToLocal(utc.Value).ToString(fmt, CultureInfo.InvariantCulture);

    /// <summary>
    /// A time as people say it: "just now", "4 min ago", "3 h ago", "2 d ago", after seven days the date and time in the configured zone; null -> "–".
    /// </summary>
    public string Ago(DateTime? utc, DateTime? now = null)
    {
        if (utc == null) return "–";
        var span = (now ?? DateTime.UtcNow) - utc.Value;
        return span.TotalMinutes < 1 ? "just now"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min ago"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} h ago"
            : span.TotalDays < 7 ? $"{(int)span.TotalDays} d ago"
            : Format(utc, Minutes);
    }

    /// <summary>How long ago, as a time element with the full time in its title.</summary>
    public IHtmlContent Relative(DateTime? utc) => Element(utc, Ago(utc));

    /// <summary>The date and time (with seconds where the order of events counts: the log, the history).</summary>
    public IHtmlContent Time(DateTime? utc, bool seconds = false) => Element(utc, Format(utc, seconds ? Seconds : Minutes));

    /// <summary>Only the time of the day ("22:44"), for something that is due soon.</summary>
    public IHtmlContent Clock(DateTime? utc) => Element(utc, Format(utc, "HH:mm"));

    // Every text here is made of digits and fixed words: nothing to encode. The script reads the time from datetime and writes a date or a time of the day anew.
    private HtmlString Element(DateTime? utc, string text)
        => new(utc is { } time
            ? $"<time datetime=\"{time.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}\" title=\"{Format(time)} {Label(time)}\">{text}</time>"
            : text);

    /// <summary>The configured zone at a time as its offset, e.g. "UTC+02:00".</summary>
    private string Label(DateTime utc)
    {
        var off = Zone().GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return off == TimeSpan.Zero ? "UTC" : $"UTC{(off < TimeSpan.Zero ? "-" : "+")}{Math.Abs(off.Hours):00}:{Math.Abs(off.Minutes):00}";
    }
}
