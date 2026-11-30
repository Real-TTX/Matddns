namespace Matddns.Services;

/// <summary>Converts UTC timestamps to the configured display time zone (UI only; the log stays UTC).</summary>
public class TimeZoneService
{
    private readonly ConfigService _config;
    private string? _cachedId;
    private TimeZoneInfo _cachedZone = TimeZoneInfo.Utc;

    public TimeZoneService(ConfigService config) => _config = config;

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

    /// <summary>Formats a UTC timestamp in the configured zone; null -> "—".</summary>
    public string Format(DateTime? utc, string fmt = "yyyy-MM-dd HH:mm:ss")
        => utc == null ? "—" : ToLocal(utc.Value).ToString(fmt);

    /// <summary>
    /// A time as people say it on a dashboard: "just now", "12 min ago", "3 h ago", "yesterday 14:05", else the date and time in the configured zone; null -> "—".
    /// </summary>
    public string Ago(DateTime? utc, DateTime? now = null)
    {
        if (utc == null) return "—";
        var span = (now ?? DateTime.UtcNow) - utc.Value;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes} min ago";
        if (span < TimeSpan.FromHours(12)) return $"{(int)span.TotalHours} h ago";
        var local = ToLocal(utc.Value);
        var today = ToLocal(now ?? DateTime.UtcNow).Date;
        if (local.Date == today) return $"today {local:HH:mm}";
        if (local.Date == today.AddDays(-1)) return $"yesterday {local:HH:mm}";
        return local.ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>Short offset label of the configured zone, e.g. "UTC+02:00".</summary>
    public string Label()
    {
        var z = Zone();
        if (z.Id == "UTC") return "UTC";
        var off = z.GetUtcOffset(DateTime.UtcNow);
        var sign = off < TimeSpan.Zero ? "-" : "+";
        return $"UTC{sign}{Math.Abs(off.Hours):00}:{Math.Abs(off.Minutes):00}";
    }
}
