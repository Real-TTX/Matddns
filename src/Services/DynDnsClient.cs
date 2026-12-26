using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Matddns.Models;

namespace Matddns.Services;

public class DynDnsClient
{
    private readonly IHttpClientFactory _http;

    public DynDnsClient(IHttpClientFactory http) => _http = http;

    public async Task<(bool ok, string response)> UpdateAsync(DynDnsSettings settings, string hostname, string ip, CancellationToken ct)
    {
        // A rule writes one record (A or AAAA), so exactly one family is set; fill the matching
        // placeholder and leave the other empty (empty query params are dropped below).
        var isV6 = IPAddress.TryParse(ip, out var addr) && addr.AddressFamily == AddressFamily.InterNetworkV6;
        var ipv4 = isV6 ? "" : ip;
        var ipv6 = isV6 ? ip : "";

        var (zone, host) = NetcupClient.SplitHostname(hostname); // {host} and {domain}: for providers that want the name and the zone apart (Namecheap)
        var url = settings.UpdateUrl
            .Replace("{hostname}", Uri.EscapeDataString(hostname), StringComparison.OrdinalIgnoreCase)
            .Replace("{host}", Uri.EscapeDataString(host), StringComparison.OrdinalIgnoreCase)
            .Replace("{domain}", Uri.EscapeDataString(zone), StringComparison.OrdinalIgnoreCase)
            .Replace("{ipv4}", Uri.EscapeDataString(ipv4), StringComparison.OrdinalIgnoreCase)
            .Replace("{ipv6}", Uri.EscapeDataString(ipv6), StringComparison.OrdinalIgnoreCase)
            .Replace("{ip}", Uri.EscapeDataString(ip), StringComparison.OrdinalIgnoreCase)
            .Replace("{user}", Uri.EscapeDataString(settings.Username), StringComparison.OrdinalIgnoreCase)
            .Replace("{password}", Uri.EscapeDataString(settings.Password), StringComparison.OrdinalIgnoreCase);

        url = DropEmptyQueryParams(url);

        var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Matddns/1.0");

        if (!string.IsNullOrEmpty(settings.Username))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.Username}:{settings.Password}"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        try
        {
            using var resp = await client.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var ok = resp.IsSuccessStatusCode && !IsDynDnsFailure(body);
            // a refusal without a word, or with a web page, is told by its status: "HTTP 502 Bad Gateway"
            return (ok, !ok && SaysNothing(body) ? Status(resp) : Shorten(body.Trim()));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static bool SaysNothing(string body)
        => string.IsNullOrWhiteSpace(body) || body.Contains("<html", StringComparison.OrdinalIgnoreCase) || body.TrimStart().StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase);

    // HTTP/2 sends no reason phrase: then the usual one of the code
    private static string Status(HttpResponseMessage resp)
    {
        var code = (int)resp.StatusCode;
        var phrase = string.IsNullOrEmpty(resp.ReasonPhrase) ? Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(code) : resp.ReasonPhrase;
        return $"HTTP {code} {phrase}".TrimEnd();
    }

    // dyndns2 reports its status as the first whitespace-delimited token (e.g. "good 1.2.3.4", "badauth", "911").
    // Match on that token only, so an echoed IP/hostname or a JSON body (Matddns peer: {"status":"ok",...})
    // can't collide — e.g. an IPv6 hextet that happens to contain "911". Anything not a known failure code on
    // an HTTP-2xx response counts as success.
    private static readonly HashSet<string> DynDnsFailureCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "badauth", "!donator", "!yours", "notfqdn", "nohost", "numhost", "abuse", "dnserr", "911"
    };

    private static bool IsDynDnsFailure(string body)
    {
        var first = body.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first != null && DynDnsFailureCodes.Contains(first)) return true;
        // Namecheap answers HTTP 200 with XML and reports a failure as <ErrCount>1</ErrCount>
        return System.Text.RegularExpressions.Regex.IsMatch(body, @"<ErrCount>\s*[1-9]\d*\s*</ErrCount>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    // The response ends up in the rule status, the log and /api/state: an HTML error page must not be stored in full.
    private const int MaxResponseLength = 200;

    private static string Shorten(string response) =>
        response.Length <= MaxResponseLength ? response : response[..MaxResponseLength] + "…";

    // Removes query params with an empty value, e.g. an A-record push leaves "&myipv6=" -> dropped,
    // so the unused family is never sent (some providers would clear the record otherwise).
    private static string DropEmptyQueryParams(string url)
    {
        var q = url.IndexOf('?');
        if (q < 0) return url;
        var kept = url[(q + 1)..]
            .Split('&')
            .Where(p => p.Length > 0 && !p.EndsWith("=", StringComparison.Ordinal))
            .ToArray();
        return kept.Length > 0 ? $"{url[..q]}?{string.Join("&", kept)}" : url[..q];
    }
}
