using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Matddns.Models;

namespace Matddns.Services;

/// <summary>Structured result of a push update; endpoints render it as JSON (/api/update) or dyndns2 text (/nic/update).</summary>
/// <param name="Status">Canonical status: "ok" | "unauthorized" | "no-ip" | "no-host" | "error".</param>
public record PushOutcome(int HttpStatus, string Status, bool Changed, string? Ipv4, string? Ipv6, string? Message = null);

/// <summary>Receives DynDNS-style pushes. A normal receiver stores the reported IP in its source; a <b>dynamic</b>
/// receiver takes the hostname from the request and writes it straight to the named record in the target zone (Netcup, Cloudflare, Hetzner, GoDaddy).</summary>
public class PushReceiver
{
    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly RecordWriter _writer;
    private readonly HistoryService _history;
    public PushReceiver(ConfigService config, LogService log, RecordWriter writer, HistoryService history)
    {
        _config = config;
        _log = log;
        _writer = writer;
        _history = history;
    }

    public static string NewToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();

    /// <summary>Constant-time token comparison (avoids a character-timing side channel on the shared secret).</summary>
    public static bool TokenEquals(string? stored, string? provided)
    {
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(provided)) return false;
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(stored),
            System.Text.Encoding.UTF8.GetBytes(provided));
    }

    /// <summary>
    /// Accepts explicit per-family values (ipv4/ipv6) and/or a legacy single value (ipAuto, family auto-detected);
    /// falls back to the caller IP. <paramref name="hostname"/> is only used by dynamic receivers.
    /// </summary>
    public async Task<PushOutcome> UpdateAsync(string? token, string? hostname, string? ipv4, string? ipv6, string? ipAuto, string? callerIp, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            _log.Log(LogLevel.Warn, "push", $"rejected: no token supplied (from {callerIp ?? "?"})");
            return new PushOutcome(401, "unauthorized", false, null, null);
        }

        var grp = _config.Read(c => c.Sources.FirstOrDefault(s =>
            s.Kind == SourceKind.Push && s.Push != null && TokenEquals(s.Push.Token, token)));
        if (grp == null)
        {
            _log.Log(LogLevel.Warn, "push", $"rejected: token matches no DynDNS Server source (from {callerIp ?? "?"})");
            return new PushOutcome(401, "unauthorized", false, null, null);
        }

        string? newV4 = null, newV6 = null;
        void Consider(string? s, bool onlyPublic = false)
        {
            if (Canonical(s) is not { } a) return;
            var text = a.ToString();
            if (onlyPublic && !(a.AddressFamily == AddressFamily.InterNetworkV6 ? IpFilter.IsGlobalV6(text) : IpFilter.IsPublicV4(text))) return;
            if (a.AddressFamily == AddressFamily.InterNetworkV6) newV6 ??= text;
            else newV4 ??= text;
        }
        Consider(ipv4);
        Consider(ipv6);
        Consider(ipAuto);
        // No address given: the caller's, but only a public one (behind a proxy without forwarded headers it would be the proxy's private address).
        if (newV4 == null && newV6 == null) Consider(callerIp, onlyPublic: true);

        if (newV4 == null && newV6 == null)
        {
            _log.Log(LogLevel.Warn, $"src:{grp.Name}", $"push had no usable IP address (from {callerIp ?? "?"})");
            return new PushOutcome(400, "no-ip", false, null, null);
        }

        var joined = string.Join(" ", new[] { newV4, newV6 }.Where(x => x != null));

        // a dynamic rule pointing at this source turns it into a wildcard receiver
        var dynRule = _config.Read(c => c.Rules.FirstOrDefault(r => r.Enabled && r.Dynamic && r.DynamicSourceId == grp.Id));
        if (dynRule != null)
            return await DynamicAsync(grp, dynRule, hostname, newV4, newV6, joined, callerIp, ct);

        // normal receiver: store into the single entry; the updater writes it via its rules
        var changed = false;
        // a router that reports the same address every few minutes only moves LastChecked: kept in memory, not written to config.json each time
        _config.MutateState(c =>
        {
            var g = c.Sources.FirstOrDefault(s => s.Id == grp.Id);
            if (g == null) return false;
            var before = UpdaterService.Fingerprint(g);
            if (g.Entries.Count == 0) g.Entries.Add(new SourceEntry { Label = "Pushed IP" });
            var e = g.Entries[0];
            // only touch the families that were supplied; keep the other one as-is
            if (newV4 != null) { if (e.CurrentIp != newV4) changed = true; e.CurrentIp = newV4; }
            if (newV6 != null) { if (e.CurrentIpv6 != newV6) changed = true; e.CurrentIpv6 = newV6; }
            e.Label = "Pushed IP";
            e.LastChecked = DateTime.UtcNow;
            e.LastError = null;
            return UpdaterService.Fingerprint(g) != before;
        });

        _log.Log(LogLevel.Info, $"src:{grp.Name}", $"push from {callerIp ?? "?"}: {joined}{(changed ? " (changed)" : " (unchanged)")}");
        return new PushOutcome(200, "ok", changed, newV4, newV6);
    }

    /// <summary>
    /// An address as it is written: <c>::ffff:1.2.3.4</c> becomes <c>1.2.3.4</c>, IPv6 is written short; null for anything else. An IPv4 address must be written in
    /// the usual four numbers: <c>1.2.3</c> or <c>0x7f.1</c>, which the parser also takes, are refused rather than published as something else.
    /// </summary>
    internal static IPAddress? Canonical(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || !IPAddress.TryParse(s.Trim(), out var a)) return null;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4(); // ::ffff:1.2.3.4 -> 1.2.3.4 (dual-stack caller IP)
        else if (a.AddressFamily == AddressFamily.InterNetwork && a.ToString() != s.Trim()) return null;
        if (a.AddressFamily == AddressFamily.InterNetworkV6 && a.ScopeId != 0) return null; // fe80::1%eth0 is no address for DNS
        return a;
    }

    /// <summary>The most hosts one dynamic receiver keeps as entries; beyond that the ones that reported least recently go.</summary>
    public const int MaxDynamicEntries = 256;

    /// <summary>Dynamic receiver: validate the hostname against the configured namespace, then write the record to the zone of its domain group.</summary>
    private async Task<PushOutcome> DynamicAsync(SourceGroup grp, Rule rule, string? hostname, string? newV4, string? newV6, string joined, string? callerIp, CancellationToken ct)
    {
        var host = (hostname ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        var baseFqdn = rule.DynamicBaseFqdn.Trim('.').ToLowerInvariant();
        var zone = rule.DynamicZone.Trim('.').ToLowerInvariant();

        if (string.IsNullOrEmpty(baseFqdn) || string.IsNullOrEmpty(zone) || string.IsNullOrWhiteSpace(rule.DomainGroupId))
            return Reject(grp, "dynamic rule is not fully configured (target zone / namespace)", callerIp);
        if (string.IsNullOrEmpty(host))
            return Reject(grp, "no hostname supplied", callerIp);
        if (!IsValidHostname(host))
            return Reject(grp, "not a valid hostname", callerIp);
        if (!(host == baseFqdn || host.EndsWith("." + baseFqdn, StringComparison.Ordinal)))
        {
            _log.Log(LogLevel.Warn, $"src:{grp.Name}", $"dynamic push rejected: '{host}' is not under {baseFqdn} (from {callerIp ?? "?"})");
            return new PushOutcome(403, "no-host", false, null, null, $"'{host}' is not under {baseFqdn}");
        }

        var recordName = host == zone ? "@"
            : host.EndsWith("." + zone, StringComparison.Ordinal) ? host[..^(zone.Length + 1)]
            : host;

        var dgrp = _config.Read(c => c.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId && RecordWriter.CanCreate(d.Kind)));
        if (dgrp == null)
            return Reject(grp, "target zone not found", callerIp);

        bool any = false, changed = false;
        string? err = null;
        foreach (var (type, value) in new[] { (DnsRecordType.A, newV4), (DnsRecordType.AAAA, newV6) })
        {
            if (value == null) continue;
            var entry = new DomainEntry { Hostname = host, Type = type, RecordName = recordName, Domain = zone };
            var (ok, msg) = await _writer.WriteAsync(dgrp, entry, value, ct);
            if (!ok) { err = msg; continue; }
            any = true;
            if (_history.Record(rule.Id, host, type.ToString(), value, grp.Name) != null) changed = true;
        }

        // record the pushed host as a per-hostname entry (for display / state)
        _config.MutateState(c =>
        {
            var g = c.Sources.FirstOrDefault(s => s.Id == grp.Id);
            if (g == null) return false;
            var before = UpdaterService.Fingerprint(g);
            var e = g.Entries.FirstOrDefault(x => string.Equals(x.Label, host, StringComparison.OrdinalIgnoreCase));
            if (e == null)
            {
                // only a host that was written gets an entry: random names under the namespace must not fill config.json
                if (!any) return false;
                e = new SourceEntry { Label = host, LastChecked = DateTime.UtcNow };
                g.Entries.Add(e);
                if (g.Entries.Count > MaxDynamicEntries)
                {
                    var oldest = g.Entries.OrderBy(x => x.LastChecked ?? DateTime.MinValue).Take(g.Entries.Count - MaxDynamicEntries).Select(x => x.Id).ToHashSet();
                    g.Entries.RemoveAll(x => oldest.Contains(x.Id));
                    c.DropSourceEntries(oldest);
                }
            }
            if (newV4 != null) e.CurrentIp = newV4;
            if (newV6 != null) e.CurrentIpv6 = newV6;
            e.LastChecked = DateTime.UtcNow;
            e.LastError = any ? null : err;
            return UpdaterService.Fingerprint(g) != before;
        });

        if (!any)
        {
            _log.Log(LogLevel.Error, $"src:{grp.Name}", $"dynamic push {host}: {err}");
            return new PushOutcome(502, "error", false, newV4, newV6, err);
        }
        _log.Log(LogLevel.Info, $"src:{grp.Name}", $"dynamic push {host} -> {joined}{(changed ? " (changed)" : " (unchanged)")}");
        return new PushOutcome(200, "ok", changed, newV4, newV6);
    }

    private PushOutcome Reject(SourceGroup grp, string reason, string? callerIp)
    {
        _log.Log(LogLevel.Warn, $"src:{grp.Name}", $"dynamic push rejected: {reason} (from {callerIp ?? "?"})");
        return new PushOutcome(400, "no-host", false, null, null, reason);
    }

    // Dot-separated DNS labels (letters, digits, '-', '_'; 1-63 chars, not starting/ending with '-'), at most 253 characters in total.
    private static readonly Regex HostnamePattern = new(
        @"^(?=.{1,253}$)[a-z0-9_]([a-z0-9_-]{0,61}[a-z0-9_])?(\.[a-z0-9_]([a-z0-9_-]{0,61}[a-z0-9_])?)*$",
        RegexOptions.Compiled);

    /// <summary>Expects an already lower-cased hostname without a trailing dot.</summary>
    public static bool IsValidHostname(string host) => HostnamePattern.IsMatch(host);

    /// <summary>Reads the password from an HTTP Basic auth header value, or null.</summary>
    public static string? BasicAuthPassword(string? authHeader)
    {
        if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(authHeader["Basic ".Length..].Trim()));
            var idx = decoded.IndexOf(':');
            return idx >= 0 ? decoded[(idx + 1)..] : decoded;
        }
        catch { return null; }
    }
}
