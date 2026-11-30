using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Matddns.Models;

namespace Matddns.Services;

/// <summary>What a request reaches: the DynDNS receiver and the peer pull, the other APIs, or the pages (everything else, also the sign-in).</summary>
public enum RegionScope { Updates, Apis, Pages }

/// <summary>Whether an address may come in, its country (when the database was asked) and why.</summary>
public sealed record RegionVerdict(bool Allowed, string? Country, string Reason);

/// <summary>
/// The region block (<see cref="RegionBlockSettings"/>): decides by the country of the caller's address whether a request may reach a guarded part of Matddns.
/// The own networks (private, loopback, link-local, CGNAT, ULA) always may: they have no country, and the administrator on the LAN can always get in.
/// <b>Fail closed:</b> while the block is on and the country database cannot be read, a guarded request from a public address is refused.
/// Refused requests are counted (per country, since the start), not logged one by one, so a scan from abroad does not fill the log.
/// </summary>
public sealed partial class RegionGuard
{
    private readonly ConfigService _config;
    private readonly GeoIpService _geo;
    private readonly ConcurrentDictionary<string, long> _blocked = new(StringComparer.Ordinal);
    private long _blockedTotal;

    public RegionGuard(ConfigService config, GeoIpService geo)
    {
        _config = config;
        _geo = geo;
    }

    /// <summary>The paths of the DynDNS receiver and of the peer pull.</summary>
    private static readonly string[] UpdatePaths = ["/api/update", "/nic/update", "/update", "/api/source"];

    public static RegionScope ScopeOf(PathString path)
    {
        if (UpdatePaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase))) return RegionScope.Updates;
        if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || path.Equals("/healthz", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/signout-backchannel", StringComparison.OrdinalIgnoreCase))
            return RegionScope.Apis;
        return RegionScope.Pages;
    }

    public static bool Guards(RegionBlockSettings s, RegionScope scope)
        => s.Enabled && scope switch
        {
            RegionScope.Updates => s.Updates,
            RegionScope.Apis => s.Apis,
            _ => s.Pages,
        };

    /// <summary>The decision for <paramref name="address"/> under <paramref name="s"/> (the scope is checked by the caller).</summary>
    public RegionVerdict Check(IPAddress? address, RegionBlockSettings s)
    {
        if (address == null || IsOwnNetwork(address)) return new(true, null, "own network");

        string? country;
        try { country = _geo.CountryOf(address); }
        catch (InvalidOperationException ex) { return new(false, null, $"no country database ({ex.Message})"); }

        var listed = country != null && s.Countries.Contains(country, StringComparer.OrdinalIgnoreCase);
        var allowed = s.Mode == RegionMode.Allow ? listed : !listed;
        var reason = (s.Mode, listed) switch
        {
            (RegionMode.Allow, true) => "allowed country",
            (RegionMode.Allow, false) => country == null ? "unknown country" : "country not allowed",
            (_, true) => "blocked country",
            _ => "country not blocked",
        };
        return new(allowed, country, reason);
    }

    /// <summary>Checks a request; counts a refusal. True = it may go on.</summary>
    public bool Admit(HttpContext http, out RegionVerdict verdict)
    {
        var settings = _config.Read(c => c.Settings.RegionBlock);
        verdict = new(true, null, "not guarded");
        if (!Guards(settings, ScopeOf(http.Request.Path))) return true;

        verdict = Check(http.Connection.RemoteIpAddress, settings);
        if (verdict.Allowed) return true;

        Interlocked.Increment(ref _blockedTotal);
        _blocked.AddOrUpdate(verdict.Country ?? "??", 1, (_, n) => n + 1);
        return false;
    }

    /// <summary>Requests refused since the start, and the countries most of them came from.</summary>
    public (long Total, IReadOnlyList<(string Country, long Count)> Top) Blocked()
        => (Interlocked.Read(ref _blockedTotal), _blocked.OrderByDescending(p => p.Value).Take(8).Select(p => (p.Key, p.Value)).ToList());

    /// <summary>
    /// Addresses that are never guarded: loopback, unspecified, IPv4 private (10/8, 172.16/12, 192.168/16), link-local (169.254/16, fe80::/10),
    /// CGNAT and Tailscale (100.64/10), IPv6 unique local (fc00::/7) and site-local (fec0::/10).
    /// </summary>
    public static bool IsOwnNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                   || b[0] == 0;
        }
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
    }

    [GeneratedRegex("^[A-Z]{2}$")]
    private static partial Regex CountryCode();

    /// <summary>The countries of a text such as <c>de, AT ch</c>: upper case, each once, in order; the words that are not a code in <paramref name="wrong"/>.</summary>
    public static List<string> ParseCountries(string? text, out List<string> wrong)
    {
        wrong = new();
        var codes = new List<string>();
        foreach (var part in (text ?? "").Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var code = part.Trim().ToUpperInvariant();
            if (!CountryCode().IsMatch(code)) wrong.Add(part.Trim());
            else if (!codes.Contains(code)) codes.Add(code);
        }
        return codes;
    }
}

/// <summary>The middleware of the region block: before anything else of Matddns answers (after the forwarded headers, so the address is the caller's).</summary>
public static class RegionBlock
{
    public const string RefusedText = "Matddns is not available from your region.";

    public static IApplicationBuilder UseRegionBlock(this IApplicationBuilder app)
        => app.Use(async (http, next) =>
        {
            var guard = http.RequestServices.GetRequiredService<RegionGuard>();
            if (guard.Admit(http, out _))
            {
                await next(http);
                return;
            }

            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(RefusedText);
        });
}
