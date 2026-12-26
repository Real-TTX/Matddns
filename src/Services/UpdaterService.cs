using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Matddns.Models;

namespace Matddns.Services;

public class UpdaterService : BackgroundService
{
    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly PublicIpClient _publicIp;
    private readonly DnsLookupClient _dns;
    private readonly FritzboxClient _fritz;
    private readonly UnifiClient _unifi;
    private readonly UnifiCloudClient _unifiCloud;
    private readonly MatddnsClient _matddns;
    private readonly RecordWriter _writer;
    private readonly SourceResolver _resolver;
    private readonly ReachabilityChecker _reach;
    private readonly HistoryService _history;
    private readonly NotificationService _notify;
    private readonly SourceAttempts _attempts;

    // one evaluation pass at a time: the periodic loop and an on-demand run (management API) never overlap
    private readonly SemaphoreSlim _pass = new(1, 1);

    // ends the passes asked for through the APIs when the app stops (they run detached from the request that asked)
    private readonly CancellationTokenSource _stop = new();

    // A pass asked for through the APIs: _demandPending until a pass takes it (the next one that starts, forced; never more than one waits),
    // _runnerActive while the background task that runs such passes is there. Under _demandGate, like the start of every pass.
    private readonly object _demandGate = new();
    private bool _demandPending;
    private bool _runnerActive;
    private volatile bool _passActive;
    private long _lastPassTicks;
    private long _lastPassStartTicks;
    private int _passes;

    // Netcup legacy: when each zone (of one account) was last compared with the provider and its TTL read
    private readonly ConcurrentDictionary<string, DateTime> _zoneChecked = new();

    /// <summary>How often a Netcup zone is compared with the provider (records changed by hand are written again) and its TTL read.</summary>
    internal static readonly TimeSpan ZoneCheckInterval = TimeSpan.FromHours(1);

    /// <summary>When a check of a zone failed (no answer, a login refused), the next one comes this much later instead of an hour.</summary>
    internal static readonly TimeSpan ZoneCheckRetry = TimeSpan.FromMinutes(5);

    /// <summary>The clock of the hourly zone check (the tests move it).</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>A record Matddns created is deleted at most this many times in vain; then it is given up (and said so in the log).</summary>
    internal const int MaxDeleteAttempts = 20;

    /// <summary>Lookups of the public IP in a row that may find nothing before the last address is dropped.</summary>
    internal const int MaxPublicIpMisses = 3;

    /// <summary>A pass runs now (the periodic one or one asked for).</summary>
    public bool Running => _passActive;

    /// <summary>When the last pass ended (UTC); null = none since the start.</summary>
    public DateTime? LastPassAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastPassTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// When the last pass that has finished started (UTC); null = none since the start. A pass reads the configuration after its start, so once this is
    /// at or after the <see cref="RunRequest.RequestedAt"/> of a <see cref="RequestRun"/>, every change made before that request was evaluated.
    /// </summary>
    public DateTime? LastPassStartedAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastPassStartTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>How many passes have finished since the start (the tests count them).</summary>
    internal int PassesFinished => Volatile.Read(ref _passes);

    public UpdaterService(
        ConfigService config,
        LogService log,
        PublicIpClient publicIp,
        DnsLookupClient dns,
        FritzboxClient fritz,
        UnifiClient unifi,
        UnifiCloudClient unifiCloud,
        MatddnsClient matddns,
        RecordWriter writer,
        SourceResolver resolver,
        ReachabilityChecker reach,
        HistoryService history,
        NotificationService notify,
        SourceAttempts attempts)
    {
        _config = config;
        _log = log;
        _publicIp = publicIp;
        _dns = dns;
        _fritz = fritz;
        _unifi = unifi;
        _unifiCloud = unifiCloud;
        _matddns = matddns;
        _writer = writer;
        _resolver = resolver;
        _reach = reach;
        _history = history;
        _notify = notify;
        _attempts = attempts;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.Log(LogLevel.Info, "updater", "Background updater started");
        _log.ApplyRetention();
        var lastRetention = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(force: false, stoppingToken);
                if ((DateTime.UtcNow - lastRetention).TotalHours >= 1)
                {
                    _log.ApplyRetention();
                    lastRetention = DateTime.UtcNow;
                }
                _config.Flush(onlyWhenDue: true);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                break; // Matddns stops: what the pass had not finished is neither a failure nor saved
            }
            catch (Exception ex)
            {
                _log.Log(LogLevel.Error, "updater", $"loop: {ex.Message}");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); } catch { }
        }
    }

    /// <summary>The runtime state that is only in memory (when the sources were last asked, when the rules last ran) is written at shutdown.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        await base.StopAsync(cancellationToken);
        _config.Flush();
    }

    // One pass: the sources that are due, then the rules. A cancellation ends it without counting anything as a failure.
    // A pass asked for that waits is taken by the pass that starts now (it is forced then). With onlyAsked a pass runs only for such a one.
    private async Task PassAsync(bool force, CancellationToken ct, bool onlyAsked = false)
    {
        await _pass.WaitAsync(ct);
        long startTicks;
        lock (_demandGate)
        {
            if (_demandPending) { force = true; _demandPending = false; }
            else if (onlyAsked) { _pass.Release(); return; } // taken by the pass before
            _passActive = true;
            startTicks = DateTime.UtcNow.Ticks; // before the configuration is read: a change made before it is in this pass
        }
        var finished = false;
        try
        {
            await RefreshSourcesAsync(ct);
            await RunRulesAsync(ct, force);
            finished = true;
        }
        finally
        {
            // a pass that ended with an error has finished too (a caller waiting for it must not wait in vain); a cancelled one has not
            if (finished || !ct.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _lastPassTicks, DateTime.UtcNow.Ticks);
                Interlocked.Exchange(ref _lastPassStartTicks, startTicks);
                Interlocked.Increment(ref _passes);
            }
            _passActive = false;
            _pass.Release();
        }
    }

    /// <summary>
    /// Runs one evaluation pass now instead of waiting for the next 15-second cycle and waits for it:
    /// refreshes the sources that are due and evaluates every enabled rule, ignoring the error back-off. A rule whose
    /// chosen value did not change is not written again, so this never causes needless DNS updates.
    /// </summary>
    public Task RunNowAsync(CancellationToken ct) => PassAsync(force: true, ct);

    /// <summary>
    /// The answer to a pass asked for: <paramref name="Started"/> when it starts now, <paramref name="Running"/> when a pass runs (or is about to),
    /// <paramref name="RequestedAt"/> when Matddns took the request (UTC): a whole pass that starts at or after it follows.
    /// </summary>
    public readonly record struct RunRequest(bool Started, bool Running, DateTime RequestedAt);

    /// <summary>
    /// Starts a pass like <see cref="RunNowAsync"/> in the background, detached from the caller (<c>POST /api/v1/run</c>, the platform action
    /// <c>runNow</c>): a caller that goes away cancels nothing, only the app stopping does. A pass that already runs is not started twice:
    /// the answer is <c>Started = false</c>, and one more pass follows it, so a change made before the question is evaluated too. However often
    /// it is asked meanwhile, one pass waits at most; the next pass that starts (the periodic one too) takes it and is forced.
    /// </summary>
    public RunRequest RequestRun()
    {
        lock (_demandGate)
        {
            var requestedAt = DateTime.UtcNow;
            var started = !_passActive && !_demandPending;
            _demandPending = true;
            if (!_runnerActive)
            {
                _runnerActive = true;
                _ = Task.Run(RunAskedAsync, CancellationToken.None);
            }
            return new RunRequest(started, true, requestedAt);
        }
    }

    private async Task RunAskedAsync()
    {
        var ct = _stop.Token;
        while (true)
        {
            lock (_demandGate)
            {
                if (!_demandPending || ct.IsCancellationRequested)
                {
                    _runnerActive = false;
                    return;
                }
            }
            try { await PassAsync(force: true, ct, onlyAsked: true); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { _log.Log(LogLevel.Error, "updater", $"run: {ex.Message}"); }
        }
    }

    // ---- sources ----

    // When a source without any entry (a UniFi console that refuses the sign-in, a peer that answers nothing) was last asked: it waits its interval too,
    // instead of being asked every 15 seconds (a UniFi console locks an account out after too many failed sign-ins).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _emptyAttempts = new();

    /// <summary>A source is due when an entry was never asked or its interval has passed; one without entries when its interval passed since the last try.</summary>
    internal static bool SourceDue(SourceGroup group, DateTime now, int intervalSeconds, DateTime lastEmptyAttempt)
        => group.Entries.Count == 0
            ? (now - lastEmptyAttempt).TotalSeconds >= intervalSeconds
            : group.Entries.Any(e => e.LastChecked == null || (now - e.LastChecked.Value).TotalSeconds >= intervalSeconds);

    private async Task RefreshSourcesAsync(CancellationToken ct)
    {
        var cfg = _config.Current;
        var now = DateTime.UtcNow;
        _attempts.Keep(cfg.Sources.Select(g => g.Id));

        foreach (var group in cfg.Sources)
        {
            if (_attempts.TakeAsked(group.Id)) _emptyAttempts.TryRemove(group.Id, out _);
            var interval = Math.Max(group.IntervalSeconds, 15); // never poll a network source more often than the 15s loop
            if (!SourceDue(group, now, interval, _emptyAttempts.GetValueOrDefault(group.Id))) continue;
            if (group.Entries.Count == 0) _emptyAttempts[group.Id] = now;

            var before = group.Entries.ToDictionary(e => e.Id, e => e.LastError);

            // Push sources are not polled: their IP arrives via PushReceiver.
            switch (group.Kind)
            {
                case SourceKind.PublicIp: await RefreshPublicIpAsync(group, ct); break;
                case SourceKind.Unifi when group.Unifi is { } unifi: await RefreshUnifiAsync(group, unifi, ct); break;
                case SourceKind.UnifiCloud when group.UnifiCloud is { } cloud: await RefreshUnifiCloudAsync(group, cloud, ct); break;
                case SourceKind.Matddns when group.Matddns is { } peer: await RefreshMatddnsPeerAsync(group, peer, ct); break;
                case SourceKind.Static: RefreshStatic(group); break;
                case SourceKind.Dns: await RefreshDnsAsync(group, ct); break;
                case SourceKind.Fritzbox when group.Fritzbox is { } fritz: await RefreshFritzboxAsync(group, fritz, ct); break;
            }
            // a call that was cancelled (Matddns stops) may have answered "no address": nothing of it is told
            ct.ThrowIfCancellationRequested();
            if (group.Kind != SourceKind.Push) NotifySourceChanges(group, before);
        }
    }

    /// <summary>
    /// Tells about the entries of <paramref name="group"/> that started to fail or work again since <paramref name="before"/> (their errors before the
    /// refresh): once at the first failure (a changed error text is no new failure) and once on the recovery, so a WAN that stays down sends one message.
    /// </summary>
    private void NotifySourceChanges(SourceGroup group, IReadOnlyDictionary<string, string?> before)
    {
        var entries = _config.Read(c => c.Sources.FirstOrDefault(g => g.Id == group.Id)?.Entries
            .Select(e => (e.Id, e.Label, e.LastError, e.CurrentIp, e.CurrentIpv6)).ToList());
        if (entries is null) return;

        foreach (var e in entries)
        {
            var was = before.GetValueOrDefault(e.Id);
            var name = string.IsNullOrWhiteSpace(e.Label) ? group.Name : $"{group.Name} · {e.Label}";
            if (was is null && e.LastError is not null)
                _notify.Notify(new Notification(NotificationKind.SourceFailure, $"Source {name} fails",
                    $"The source {name} fails: {e.LastError}. Rules that use it fall back to their next source; Matddns keeps asking it.", Source: name));
            else if (was is not null && e.LastError is null)
            {
                var addresses = string.Join(", ", new[] { e.CurrentIp, e.CurrentIpv6 }.Where(a => !string.IsNullOrEmpty(a)));
                _notify.Notify(new Notification(NotificationKind.SourceRecovery, $"Source {name} works again",
                    $"The source {name} works again{(addresses.Length > 0 ? $": {addresses}" : "")}.", Value: addresses.Length > 0 ? addresses : null, Source: name));
            }
        }
    }

    // A poll that only moves LastChecked is kept in memory (ConfigService.MutateState); a new address, label or error is saved at once.
    private void MutateGroup(string groupId, Action<SourceGroup> change) =>
        _config.MutateState(c =>
        {
            var group = c.Sources.FirstOrDefault(x => x.Id == groupId);
            if (group == null) return false;
            var before = Fingerprint(group);
            change(group);
            return Fingerprint(group) != before;
        });

    internal static string Fingerprint(SourceGroup group)
        => string.Join('|', group.Entries.Select(e => $"{e.Id};{e.Label};{e.InterfaceName};{e.CurrentIp};{e.CurrentIpv6};{e.LastError}"));

    internal static string Fingerprint(Rule rule)
        => $"{rule.LastResult};{rule.LastError};{rule.LastValue};{rule.LastUsedSourceId};{rule.FailCount};{rule.LastChange:O};{rule.LastSourceSignature}";

    // A source that did not answer: in the log once, when that is news; the same again only as Debug, so one broken source does not bury the rest.
    private void SourceFailed(SourceGroup group, LogLevel level, string message, string error)
        => _log.Log(_attempts.Failed(group.Id, error) ? level : LogLevel.Debug, $"src:{group.Name}", message);

    private void SourceAnswered(SourceGroup group, string details)
    {
        if (_attempts.Answered(group.Id)) _log.Log(LogLevel.Info, $"src:{group.Name}", $"{group.Name} answers again.");
        _log.Log(LogLevel.Debug, $"src:{group.Name}", details);
    }

    private void MarkEntriesFailed(string groupId, string error) =>
        MutateGroup(groupId, g =>
        {
            foreach (var entry in g.Entries)
            {
                entry.LastChecked = DateTime.UtcNow;
                entry.LastError = error;
            }
        });

    // Sources with a single address pair (public IP, static, DNS, FRITZ!Box) keep it in their first entry.
    private void WriteSingleEntry(string groupId, string label, string? ipv4, string? ipv6, string? error, bool updateAddresses = true) =>
        MutateGroup(groupId, g =>
        {
            if (g.Entries.Count == 0) g.Entries.Add(new SourceEntry());
            var entry = g.Entries[0];
            entry.Label = label;
            if (updateAddresses)
            {
                entry.CurrentIp = ipv4;
                entry.CurrentIpv6 = ipv6;
            }
            entry.LastChecked = DateTime.UtcNow;
            entry.LastError = error;
        });

    private async Task RefreshPublicIpAsync(SourceGroup group, CancellationToken ct)
    {
        var ip = await _publicIp.GetPublicIpAsync(ct);
        var ipv6 = await _publicIp.GetPublicIpv6Async(ct);
        ct.ThrowIfCancellationRequested(); // the clients answer null when cancelled: that is no "no IP"
        string? error = null;
        MutateGroup(group.Id, g =>
        {
            if (g.Entries.Count == 0) g.Entries.Add(new SourceEntry());
            var entry = g.Entries[0];
            entry.Label = "Public IP";
            error = ApplyPublicIp(entry, ip, ipv6);
            entry.LastChecked = DateTime.UtcNow;
        });
        if (error == null) SourceAnswered(group, $"Public IP v4={ip ?? "-"} v6={ipv6 ?? "-"}");
        else SourceFailed(group, LogLevel.Warn, $"public IP: {error}", error);
    }

    /// <summary>
    /// Takes a lookup of the public IP into <paramref name="entry"/>: an address that was not found keeps the last one, with the error set, until
    /// <see cref="MaxPublicIpMisses"/> lookups in a row found nothing (a short outage of the echo services must not empty the records' source).
    /// Returns the error (null when every address that was there was found again).
    /// </summary>
    internal static string? ApplyPublicIp(SourceEntry entry, string? ipv4, string? ipv6)
    {
        (entry.CurrentIp, entry.MissesIpv4, var kept4) = KeepLast(entry.CurrentIp, ipv4, entry.MissesIpv4);
        (entry.CurrentIpv6, entry.MissesIpv6, var kept6) = KeepLast(entry.CurrentIpv6, ipv6, entry.MissesIpv6);

        string? error;
        if (kept4 || kept6)
        {
            var family = kept4 && kept6 ? "the public IP" : kept4 ? "the public IPv4" : "the public IPv6";
            var misses = Math.Max(entry.MissesIpv4, entry.MissesIpv6);
            error = $"could not look up {family}; keeping the last address ({misses} of {MaxPublicIpMisses} tries)";
        }
        else error = entry.CurrentIp == null && entry.CurrentIpv6 == null ? "no IP" : null;
        entry.LastError = error;
        return error;
    }

    private static (string? Value, int Misses, bool Kept) KeepLast(string? last, string? found, int misses)
    {
        if (found != null) return (found, 0, false);
        if (last == null) return (null, 0, false);
        misses++;
        return misses >= MaxPublicIpMisses ? (null, 0, false) : (last, misses, true);
    }

    private async Task RefreshUnifiAsync(SourceGroup group, UnifiSettings settings, CancellationToken ct)
    {
        List<UnifiClient.WanInfo> wans;
        try { wans = await _unifi.GetWansAsync(settings, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            SourceFailed(group, LogLevel.Error, $"UniFi: {ex.Message}", ex.Message);
            MarkEntriesFailed(group.Id, ex.Message);
            return;
        }

        WriteWanEntries(group.Id, wans);
        SourceAnswered(group,
            $"UniFi WANs: {string.Join(", ", wans.Select(w => $"{(string.IsNullOrEmpty(w.DisplayName) ? w.Name : w.DisplayName)} [{w.Name}]={(w.Up ? (w.Ip ?? "no-ip") : "down")}"))}");
    }

    // Upsert one source entry per WAN (matched by interface group name).
    private void WriteWanEntries(string groupId, List<UnifiClient.WanInfo> wans) =>
        MutateGroup(groupId, g =>
        {
            foreach (var wan in wans)
            {
                var match = g.Entries.FirstOrDefault(e =>
                    e.InterfaceName != null &&
                    e.InterfaceName.Equals(wan.Name, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    match = new SourceEntry { InterfaceName = wan.Name };
                    g.Entries.Add(match);
                }
                // take the display name from Unifi (label follows the Unifi configuration)
                if (!string.IsNullOrWhiteSpace(wan.DisplayName))
                    match.Label = wan.DisplayName!;
                else if (string.IsNullOrWhiteSpace(match.Label))
                    match.Label = wan.Name.ToUpperInvariant();
                match.CurrentIp = wan.Ip;
                match.CurrentIpv6 = wan.Ipv6;
                match.LastChecked = DateTime.UtcNow;
                match.LastError = wan.Up ? (string.IsNullOrEmpty(wan.Ip) && string.IsNullOrEmpty(wan.Ipv6) ? "no lease" : null) : "down";
            }
        });

    private async Task RefreshUnifiCloudAsync(SourceGroup group, UnifiCloudSettings settings, CancellationToken ct)
    {
        if (group.Entries.Count == 0) return; // no gateways selected yet — nothing to poll

        List<UnifiCloudClient.HostInfo> hosts;
        try { hosts = await _unifiCloud.ListHostsAsync(settings.ApiKey, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            SourceFailed(group, LogLevel.Error, $"UniFi Cloud: {ex.Message}", ex.Message);
            MarkEntriesFailed(group.Id, ex.Message);
            return;
        }

        var byId = hosts.ToDictionary(h => h.Id, h => h, StringComparer.Ordinal);
        MutateGroup(group.Id, g =>
        {
            foreach (var e in g.Entries)
            {
                e.LastChecked = DateTime.UtcNow;
                if (e.InterfaceName != null && byId.TryGetValue(e.InterfaceName, out var host))
                {
                    // keep the user's alias (Label) — only refresh the IPs
                    e.CurrentIp = host.Ipv4;
                    e.CurrentIpv6 = host.Ipv6;
                    e.LastError = (host.Ipv4 == null && host.Ipv6 == null) ? "no public IP" : null;
                }
                else
                {
                    e.LastError = "gateway not found";
                }
            }
        });
        SourceAnswered(group,
            $"UniFi Cloud: {string.Join(", ", group.Entries.Select(e => $"{e.Label}={(byId.TryGetValue(e.InterfaceName ?? "", out var h) ? (h.Ipv4 ?? h.Ipv6 ?? "no-ip") : "missing")}"))}");
    }

    private async Task RefreshMatddnsPeerAsync(SourceGroup group, MatddnsLinkSettings peer, CancellationToken ct)
    {
        List<MatddnsClient.RemoteEntry> remote;
        try { remote = await _matddns.PullAsync(peer, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            SourceFailed(group, LogLevel.Error, $"Matddns peer: {ex.Message}", ex.Message);
            MarkEntriesFailed(group.Id, ex.Message);
            return;
        }

        MutateGroup(group.Id, g =>
        {
            var keys = remote.Select(r => r.Key).ToHashSet();
            foreach (var re in remote)
            {
                var match = g.Entries.FirstOrDefault(e => e.InterfaceName == re.Key);
                if (match == null) { match = new SourceEntry { InterfaceName = re.Key }; g.Entries.Add(match); }
                match.Label = re.Label;
                match.CurrentIp = re.Ipv4;
                match.CurrentIpv6 = re.Ipv6;
                match.LastChecked = DateTime.UtcNow;
                match.LastError = re.Error ?? ((re.Ipv4 == null && re.Ipv6 == null) ? "no IP" : null);
            }
            // entries that vanished from the peer: keep them (rules may reference them) but flag
            foreach (var e in g.Entries.Where(e => e.InterfaceName != null && !keys.Contains(e.InterfaceName)))
            {
                e.LastChecked = DateTime.UtcNow;
                e.LastError = "not on remote";
            }
        });
        SourceAnswered(group, $"Matddns peer: {remote.Count} entr{(remote.Count == 1 ? "y" : "ies")}");
    }

    private void RefreshStatic(SourceGroup group) =>
        MutateGroup(group.Id, g =>
        {
            var ip = g.Static?.Ip;
            var ipv6 = g.Static?.Ipv6;
            if (g.Entries.Count == 0)
                g.Entries.Add(new SourceEntry { Label = "Static IP" });
            var entry = g.Entries[0];
            entry.Label = "Static IP";
            entry.CurrentIp = string.IsNullOrWhiteSpace(ip) ? null : ip.Trim();
            entry.CurrentIpv6 = string.IsNullOrWhiteSpace(ipv6) ? null : ipv6.Trim();
            entry.LastChecked = DateTime.UtcNow;
            entry.LastError = (string.IsNullOrWhiteSpace(ip) && string.IsNullOrWhiteSpace(ipv6)) ? "no IP configured" : null;
        });

    private async Task RefreshDnsAsync(SourceGroup group, CancellationToken ct)
    {
        var host = group.Dns?.Hostname ?? "";
        var (v4, v6) = await _dns.ResolveAsync(host, ct);
        ct.ThrowIfCancellationRequested();
        var error = (v4 == null && v6 == null)
            ? (string.IsNullOrWhiteSpace(host) ? "no hostname configured" : "could not resolve")
            : null;
        WriteSingleEntry(group.Id, string.IsNullOrWhiteSpace(host) ? "DNS lookup" : host, v4, v6, error);
        if (error == null) SourceAnswered(group, $"DNS {host} v4={v4 ?? "-"} v6={v6 ?? "-"}");
        else SourceFailed(group, LogLevel.Warn, $"could not resolve {host}", error);
    }

    private async Task RefreshFritzboxAsync(SourceGroup group, FritzboxSettings settings, CancellationToken ct)
    {
        string? v4 = null, v6 = null, error = null;
        try { var wan = await _fritz.GetWanAsync(settings, ct); v4 = wan.Ipv4; v6 = wan.Ipv6; }
        catch (Exception ex) when (!ct.IsCancellationRequested) { error = ex.Message; }
        ct.ThrowIfCancellationRequested();

        // on a failed read keep the last known addresses
        WriteSingleEntry(group.Id, "FRITZ!Box WAN", v4, v6, error ?? ((v4 == null && v6 == null) ? "no IP" : null), updateAddresses: error == null);
        if (error == null) SourceAnswered(group, $"FRITZ!Box v4={v4 ?? "-"} v6={v6 ?? "-"}");
        else SourceFailed(group, LogLevel.Error, $"FRITZ!Box: {error}", error);
    }

    // ---- rules ----

    // A run that only moves LastRun is kept in memory; a new result, value, source or failure count is saved at once.
    private void MutateRule(string ruleId, Action<Rule> change) =>
        _config.MutateState(c =>
        {
            var rule = c.Rules.FirstOrDefault(x => x.Id == ruleId);
            if (rule == null) return false;
            var before = Fingerprint(rule);
            change(rule);
            return Fingerprint(rule) != before;
        });

    // The result of a write for the rule, unless its target changed while the pass wrote to the old one (then it was reset and writes again).
    private void MutateRuleOfTarget(Rule rule, AppConfig pass, Action<Rule> change)
    {
        var target = RuleTargets.Fingerprint(rule, pass);
        _config.Mutate(c =>
        {
            var current = c.Rules.FirstOrDefault(x => x.Id == rule.Id);
            if (current != null && RuleTargets.Fingerprint(current, c) == target) change(current);
        });
    }

    /// <summary>Netcup legacy: what one pass does in one zone of one account, in one session.</summary>
    private sealed class NetcupBatch(string key, NetcupSettings account, string zone, bool check)
    {
        public string Key { get; } = key;
        public NetcupSettings Account { get; } = account;
        public string Zone { get; } = zone;
        /// <summary>The hourly check is due: the TTL is read and every record the rules keep in the zone is compared with the provider.</summary>
        public bool Check { get; } = check;
        public List<NetcupJob> Jobs { get; } = new();
        public List<PendingRecordDelete> Deletes { get; } = new();
        public bool HasWork => Jobs.Count > 0 || Deletes.Count > 0;
    }

    /// <summary>A record of a rule in a <see cref="NetcupBatch"/>: a write the rule decided now, or (<paramref name="VerifyOnly"/>) its last value compared again.</summary>
    private sealed record NetcupJob(Rule Rule, DomainGroup Group, DomainEntry Entry, string Host, string Value, string? SourceId, int Index, string Signature, bool VerifyOnly);

    // The account (its three credentials) and the zone, hashed: the key of a session and of the hourly check.
    private static string ZoneKey(NetcupSettings a, string zone) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{a.CustomerNumber.Trim()}\n{a.ApiKey}\n{a.ApiPassword}\n{zone.ToLowerInvariant()}")));

    private bool ZoneCheckDue(string key) => !_zoneChecked.TryGetValue(key, out var at) || Clock() - at >= ZoneCheckInterval;

    private static bool IsOk(Rule r) => r.LastResult != null && r.LastResult.StartsWith("ok", StringComparison.OrdinalIgnoreCase);

    private static (DomainGroup? Group, DomainEntry? Entry) Target(Rule rule, AppConfig cfg)
    {
        var g = cfg.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId);
        return (g, g?.Entries.FirstOrDefault(e => e.Id == rule.DomainEntryId));
    }

    private async Task RunRulesAsync(CancellationToken ct, bool force = false)
    {
        var cfg = _config.Current;
        var now = DateTime.UtcNow;

        // Netcup legacy: everything of one zone (one account) goes into one session after the loop
        var batches = new Dictionary<string, NetcupBatch>();
        NetcupBatch Batch(NetcupSettings account, string zone)
        {
            var key = ZoneKey(account, zone);
            if (!batches.TryGetValue(key, out var b)) batches[key] = b = new NetcupBatch(key, account, zone, ZoneCheckDue(key));
            return b;
        }
        NetcupBatch? BatchOf(DomainGroup g, DomainEntry e) =>
            g.Kind == DomainKind.Netcup && g.Netcup is { } account ? Batch(account, RecordWriter.ZoneAndHost(e).zone) : null;

        var evaluated = new HashSet<string>();
        var unchanged = new HashSet<string>();
        foreach (var rule in cfg.Rules)
        {
            if (!rule.Enabled) continue;
            if (rule.Dynamic) continue; // push-driven; written by PushReceiver, not polled here
            var signature = SourceSignature(rule, cfg);
            // a rule that points at another record (or whose provider changed) writes now, whatever its triggers say
            if (!force && !RuleDue(rule, now, signature)) continue;

            evaluated.Add(rule.Id);
            try
            {
                if (await RunSingleRuleAsync(rule, cfg, signature, BatchOf, ct)) unchanged.Add(rule.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // stopping: nothing failed
            catch (Exception ex) { FailRule(rule, cfg, ex.Message); }
        }

        QueueDeletes(cfg, Batch, Clock());

        // A zone that is written now or due for its hourly check: every record the rules keep there is compared with the provider in the
        // same session, so a record changed at Netcup by hand is written again (at most once an hour without other work).
        foreach (var rule in cfg.Rules)
        {
            if (!rule.Enabled || rule.Dynamic) continue;
            var (g, e) = Target(rule, cfg);
            if (g is not { Kind: DomainKind.Netcup, Netcup: { } account } || e == null) continue;
            var b = Batch(account, RecordWriter.ZoneAndHost(e).zone);
            if (!b.Check && !b.Jobs.Any(j => !j.VerifyOnly) && b.Deletes.Count == 0) continue;
            if (evaluated.Contains(rule.Id) && !unchanged.Contains(rule.Id)) continue; // decided in this pass (written, failed, no source)
            if (!IsOk(rule) || rule.LastValue is not { } value || b.Jobs.Any(j => j.Rule.Id == rule.Id)) continue;
            b.Jobs.Add(new NetcupJob(rule, g, e, RecordWriter.ZoneAndHost(e).host, value, rule.LastUsedSourceId, -1, rule.LastSourceSignature ?? "", VerifyOnly: true));
        }

        foreach (var b in batches.Values)
            if (b.HasWork || b.Check)
                await RunNetcupBatchAsync(b, cfg, ct);
    }

    // A rule that failed with an exception (not a provider's answer).
    private void FailRule(Rule rule, AppConfig cfg, string message)
    {
        // leave LastSourceSignature untouched so the failed evaluation is retried next cycle
        _log.Log(LogLevel.Error, $"rule:{RuleDesc(rule, cfg)}", message);
        MutateRule(rule.Id, r => { r.LastRun = DateTime.UtcNow; r.LastResult = "error: " + message; r.LastError = message; r.FailCount++; });
        if (rule.FailCount == 0)
            _notify.Notify(new Notification(NotificationKind.Failure, $"{RuleDesc(rule, cfg)} could not be updated", $"{RuleDesc(rule, cfg)}: {message}. Matddns keeps trying."));
    }

    // Concatenated current IPs of the rule's sources; changes when any source IP changes.
    internal static string SourceSignature(Rule rule, AppConfig cfg)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var sid in rule.SourceEntryIdsInOrder)
        {
            var e = cfg.Sources.SelectMany(s => s.Entries).FirstOrDefault(x => x.Id == sid);
            sb.Append(e?.CurrentIp ?? "-").Append('/').Append(e?.CurrentIpv6 ?? "-").Append(';');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Evaluates one rule: picks its source and writes the value when it changed. A record of a Netcup legacy group is not written here but handed
    /// to the session of its zone (<paramref name="batchOf"/>). Returns true when the value was unchanged (nothing to write).
    /// </summary>
    private async Task<bool> RunSingleRuleAsync(Rule rule, AppConfig cfg, string signature, Func<DomainGroup, DomainEntry, NetcupBatch?> batchOf, CancellationToken ct)
    {
        var (dgroup, dentry) = Target(rule, cfg);
        if (dgroup == null || dentry == null)
        {
            if (rule.LastResult != "target missing")
            {
                _log.Log(LogLevel.Warn, $"rule:{RuleDesc(rule, cfg)}", "domain/entry not found");
                MutateRule(rule.Id, r =>
                {
                    r.LastRun = DateTime.UtcNow; r.LastResult = "target missing"; r.LastSourceSignature = signature;
                    r.LastError = "The record of this rule is no longer in its domain group";
                });
            }
            return false;
        }

        var chosen = await ChooseSourceAsync(rule, cfg, dentry, ct);
        ct.ThrowIfCancellationRequested(); // a check that was cancelled says "unreachable": that is no failover
        if (chosen == null)
        {
            // only log on state change (otherwise spam with OnChange every 15s)
            if (rule.LastResult != "no source")
            {
                _log.Log(LogLevel.Warn, $"rule:{RuleDesc(rule, cfg)}", "no reachable source");
                if (rule.LastRun != null) // not on the very first evaluation after a start, while the sources are still being read
                    _notify.Notify(new Notification(NotificationKind.Failure, $"{dentry.Hostname} ({dentry.Type}) has no source",
                        $"No source of the rule for {dentry.Hostname} ({dentry.Type}) has a usable address; the record keeps {rule.LastValue ?? "its value"}.",
                        dentry.Hostname, dentry.Type.ToString(), rule.LastValue));
            }
            MutateRule(rule.Id, r =>
            {
                r.LastRun = DateTime.UtcNow; r.LastResult = "no source"; r.LastSourceSignature = signature;
                r.LastError = "No source of the rule has a usable address (the record keeps its value)";
            });
            return false;
        }
        var (chosenValue, chosenSourceId, chosenIndex) = chosen.Value;

        if (rule.LastValue == chosenValue && rule.LastUsedSourceId == chosenSourceId && IsOk(rule))
        {
            MutateRule(rule.Id, r => { r.LastRun = DateTime.UtcNow; r.LastSourceSignature = signature; r.LastError = null; });
            return true;
        }

        if (batchOf(dgroup, dentry) is { } batch)
        {
            batch.Jobs.Add(new NetcupJob(rule, dgroup, dentry, RecordWriter.ZoneAndHost(dentry).host, chosenValue, chosenSourceId, chosenIndex, signature, VerifyOnly: false));
            return false;
        }

        var (ok, msg) = await _writer.WriteAsync(dgroup, dentry, chosenValue, ct);
        if (!ok) ct.ThrowIfCancellationRequested(); // a write that was cancelled did not fail (one that succeeded is kept)
        CompleteWrite(rule, cfg, dgroup, dentry, chosenValue, chosenSourceId, chosenIndex, signature, ok, msg);
        return false;
    }

    /// <summary>The plain reason of a provider's failure: the message with the provider's name in front (unless it names it already).</summary>
    internal static string ProviderError(DomainKind kind, string message)
    {
        var provider = Matddns.Support.Labels.Domain(kind);
        return message.StartsWith(provider + ":", StringComparison.OrdinalIgnoreCase) || message.StartsWith("Netcup:", StringComparison.Ordinal)
            ? message
            : $"{provider}: {message}";
    }

    // What follows a write of a rule: its state, the log, the history and the notifications.
    private void CompleteWrite(Rule rule, AppConfig cfg, DomainGroup dgroup, DomainEntry dentry, string chosenValue, string? chosenSourceId, int chosenIndex,
        string signature, bool ok, string msg)
    {
        _log.Log(ok ? LogLevel.Update : LogLevel.Error, $"rule:{RuleDesc(rule, cfg)}",
            $"{dentry.Type} {dentry.Hostname} -> {chosenValue} (src#{chosenIndex}) : {msg}");

        MutateRuleOfTarget(rule, cfg, r =>
        {
            r.LastRun = DateTime.UtcNow;
            r.LastResult = ok ? "ok: " + msg : "err: " + msg;
            r.LastError = ok ? null : ProviderError(dgroup.Kind, msg);
            // advance the signature only on success, so a failed write is retried next cycle instead of being masked
            if (ok)
            {
                r.LastChange = DateTime.UtcNow; // a successful write = the moment it was set (happens only on change due to the skip logic)
                r.FailCount = 0;
                r.LastSourceSignature = signature;
            }
            else r.FailCount++;
            r.LastValue = chosenValue;
            r.LastUsedSourceId = chosenSourceId;
        });

        var record = $"{dentry.Hostname} ({dentry.Type})";
        var source = chosenSourceId != null && _resolver.Find(cfg, chosenSourceId) is { } s ? $"{s.Group.Name} · {s.Entry.Label}" : null;
        var wasFailing = rule.LastResult is "no source" || (rule.LastResult?.StartsWith("err", StringComparison.OrdinalIgnoreCase) ?? false);
        if (ok)
        {
            if (_history.Record(rule.Id, dentry.Hostname, dentry.Type.ToString(), chosenValue, source) is { } change)
                _notify.Notify(new Notification(NotificationKind.Change, $"{record} is now {chosenValue}",
                    $"{record} is now {StatusService.Describe(change)}.", dentry.Hostname, dentry.Type.ToString(), chosenValue, change.Previous, source));
            if (wasFailing)
                _notify.Notify(new Notification(NotificationKind.Recovery, $"{record} works again",
                    $"{record} was written again: {chosenValue}.", dentry.Hostname, dentry.Type.ToString(), chosenValue, null, source));
        }
        else if (rule.FailCount == 0)
        {
            // once, at the first failure in a row; the back-off keeps trying and the recovery is told too
            _notify.Notify(new Notification(NotificationKind.Failure, $"{record} could not be updated",
                $"{record} could not be set to {chosenValue}: {msg}. Matddns keeps trying.", dentry.Hostname, dentry.Type.ToString(), chosenValue, null, source));
        }
    }

    // ---- Netcup legacy: one session per zone

    private async Task RunNetcupBatchAsync(NetcupBatch b, AppConfig cfg, CancellationToken ct)
    {
        var writes = b.Jobs.Select(j => new NetcupWrite(j.Host, j.Entry.Type.ToString(), j.Value, j.Group.Netcup?.AllowDynamic == true)).ToList();
        var removals = b.Deletes.Select(d => new NetcupRemoval(d.RecordId, d.Host, d.Type.ToString())).ToList();

        NetcupZoneResult result;
        try { result = await _writer.Netcup.SyncZoneAsync(b.Account, b.Zone, writes, removals, b.Check, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // stopping: nothing failed
        catch (Exception ex)
        {
            var error = $"Netcup: {ex.Message}";
            result = new NetcupZoneResult(error, writes.Select(_ => new NetcupWriteResult(false, error)).ToList(),
                removals.Select(_ => new NetcupRemovalResult(false, error)).ToList(), null, false);
        }

        // the check counts when Netcup answered for the zone; after a failure (no answer, a login refused) it is tried again in a few minutes, not every pass
        if (b.Check || result.ZoneRead)
            _zoneChecked[b.Key] = result.Error == null || result.ZoneRead ? Clock() : Clock() - ZoneCheckInterval + ZoneCheckRetry;
        if (result.ZoneRead) SaveZoneTtl(b, result.Ttl);
        if (result.Error != null) _log.Log(LogLevel.Error, $"netcup:{b.Zone}", result.Error);

        for (var i = 0; i < b.Jobs.Count; i++) CompleteNetcupJob(b, b.Jobs[i], result.Writes[i], cfg);
        for (var i = 0; i < b.Deletes.Count; i++) CompleteDelete(b.Deletes[i], result.Removals[i]);
    }

    private void CompleteNetcupJob(NetcupBatch b, NetcupJob job, NetcupWriteResult res, AppConfig cfg)
    {
        if (res.Ok && res.CreatedId is { } created) RememberCreated(b, job, created);

        if (!job.VerifyOnly)
        {
            CompleteWrite(job.Rule, cfg, job.Group, job.Entry, job.Value, job.SourceId, job.Index, job.Signature, res.Ok, res.Message);
            return;
        }

        if (res.Ok && !res.Changed) return; // the provider has what the rule wants
        var desc = RuleDesc(job.Rule, cfg);
        if (res.Ok)
        {
            // changed (or deleted) at the provider by hand: written again
            _log.Log(LogLevel.Update, $"rule:{desc}", $"{job.Entry.Type} {job.Entry.Hostname} was changed at Netcup; written again: {res.Message}");
            MutateRuleOfTarget(job.Rule, cfg, r => { r.LastRun = DateTime.UtcNow; r.LastResult = $"ok: {res.Message} (it was changed at Netcup)"; r.LastError = null; r.FailCount = 0; });
            return;
        }

        // the check failed: the rule is evaluated again after the back-off (no signature), so it writes its value once Netcup works again
        _log.Log(LogLevel.Error, $"rule:{desc}", $"check of {job.Entry.Hostname} ({job.Entry.Type}) at Netcup: {res.Message}");
        MutateRuleOfTarget(job.Rule, cfg, r =>
        {
            r.LastRun = DateTime.UtcNow; r.LastResult = "err: " + res.Message; r.LastError = res.Message; r.FailCount++; r.LastSourceSignature = null;
        });
        if (job.Rule.FailCount == 0)
            _notify.Notify(new Notification(NotificationKind.Failure, $"{job.Entry.Hostname} ({job.Entry.Type}) could not be checked",
                $"{job.Entry.Hostname} ({job.Entry.Type}) could not be compared with Netcup: {res.Message}. Matddns keeps trying.",
                job.Entry.Hostname, job.Entry.Type.ToString(), job.Value));
    }

    // A record Matddns created: the entry remembers its id, so it is deleted at the provider when the entry leaves its group.
    // When the entry left while it was written, the new record waits to be deleted like any other (an hour when the entry is gone).
    private void RememberCreated(NetcupBatch b, NetcupJob job, string recordId) =>
        _config.Mutate(c =>
        {
            var group = c.Domains.FirstOrDefault(g => g.Id == job.Group.Id && g.Kind == DomainKind.Netcup);
            var entry = group?.Entries.FirstOrDefault(e => e.Id == job.Entry.Id);
            if (entry != null && entry.Type == job.Entry.Type && RecordWriter.ZoneAndHost(entry) is var (zone, host)
                && zone.Equals(b.Zone, StringComparison.OrdinalIgnoreCase) && host.Equals(job.Host, StringComparison.OrdinalIgnoreCase))
            {
                entry.ProviderRecordId = recordId;
                entry.CreatedByMatddns = true;
                return;
            }
            OwnedRecords.Queue(c, new OwnedRecords.Owned(job.Group.Id, job.Group.Name, b.Account, job.Entry.Id, job.Entry.Hostname, job.Entry.Type, b.Zone, job.Host, recordId),
                away: entry == null);
        });

    // The records waiting to be deleted join the session of their zone once they are due (an entry that is gone gets an hour to come back);
    // one an entry wants again is taken back by that entry instead, at any time.
    private void QueueDeletes(AppConfig cfg, Func<NetcupSettings, string, NetcupBatch> batch, DateTime now)
    {
        foreach (var p in cfg.PendingDeletes)
        {
            if (p.Kind != DomainKind.Netcup) continue;
            var account = cfg.Domains.FirstOrDefault(g => g.Id == p.GroupId && g.Kind == DomainKind.Netcup)?.Netcup ?? p.Netcup;

            if (Heir(cfg, p, account) is { Entry: not null } heir)
            {
                var legacy = heir.Group.Kind == DomainKind.Netcup;
                _config.Mutate(c =>
                {
                    c.PendingDeletes.RemoveAll(x => x.Id == p.Id);
                    if (!legacy) return; // a group of the CloudDNS API keeps the record without an id of the legacy API (Matddns deletes none there)
                    var entry = c.Domains.FirstOrDefault(g => g.Id == heir.Group.Id)?.Entries.FirstOrDefault(e => e.Id == heir.Entry.Id);
                    if (entry is { ProviderRecordId: null })
                    {
                        entry.ProviderRecordId = p.RecordId;
                        entry.CreatedByMatddns = true;
                    }
                });
                _log.Log(LogLevel.Info, $"netcup:{p.Zone}", $"{p.Hostname} ({p.Type}) is kept: {heir.Entry.Hostname} in '{heir.Group.Name}' wants it");
                continue;
            }

            // Due: after its wait, or at once when an entry wants a record at its name that cannot stand beside it (a CNAME and another type):
            // the old entry is not coming back then.
            var due = p.NextTry is not { } next || next <= now || (p.Attempts == 0 && Displaced(cfg, p));
            if (!due) continue;
            if (account == null)
            {
                DropDelete(p.Id);
                _log.Log(LogLevel.Warn, $"netcup:{p.Zone}", $"{p.Hostname} ({p.Type}) cannot be deleted: no account is known for it");
                continue;
            }
            batch(account, p.Zone).Deletes.Add(p);
        }
    }

    // The entries of the Netcup groups (legacy and the CloudDNS API) at the zone and name of a record waiting to be deleted.
    private static IEnumerable<(DomainGroup Group, DomainEntry Entry)> AtName(AppConfig cfg, PendingRecordDelete p) =>
        cfg.Domains
            .Where(g => g.Kind is DomainKind.Netcup or DomainKind.NetcupCloud)
            .SelectMany(g => g.Entries.Select(e => (Group: g, Entry: e)))
            .Where(x => RecordWriter.ZoneAndHost(x.Entry) is var (zone, host)
                && zone.Equals(p.Zone, StringComparison.OrdinalIgnoreCase) && host.Equals(p.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The entry that wants a record waiting to be deleted again: the same zone, name and type in a Netcup legacy group of the same customer (whatever
    /// API key opens it), or in a group of the CloudDNS API (it has no customer number; the zone belongs to one customer at Netcup all the same).
    /// </summary>
    private static (DomainGroup Group, DomainEntry? Entry) Heir(AppConfig cfg, PendingRecordDelete p, NetcupSettings? account) =>
        AtName(cfg, p).FirstOrDefault(x => x.Entry.Type == p.Type && x.Group.Kind switch
        {
            DomainKind.Netcup => x.Group.Netcup != null && account != null && NetcupClient.SameCustomer(x.Group.Netcup, account),
            DomainKind.NetcupCloud => x.Group.NetcupCloud != null,
            _ => false,
        });

    private static bool Displaced(AppConfig cfg, PendingRecordDelete p) =>
        AtName(cfg, p).Any(x => x.Entry.Type != p.Type && (x.Entry.Type == DnsRecordType.CNAME || p.Type == DnsRecordType.CNAME));

    private void DropDelete(string id) => _config.Mutate(c => c.PendingDeletes.RemoveAll(x => x.Id == id));

    private void CompleteDelete(PendingRecordDelete p, NetcupRemovalResult res)
    {
        if (res.Ok)
        {
            DropDelete(p.Id);
            _log.Log(LogLevel.Info, $"netcup:{p.Zone}", res.Removed
                ? $"deleted {p.Hostname} ({p.Type}) at Netcup: Matddns had created it and it left the domain group '{p.GroupName}'"
                : $"{p.Hostname} ({p.Type}) not deleted: {res.Message}");
            return;
        }

        var attempts = p.Attempts + 1;
        if (attempts >= MaxDeleteAttempts)
        {
            DropDelete(p.Id);
            _log.Log(LogLevel.Error, $"netcup:{p.Zone}", $"gave up deleting {p.Hostname} ({p.Type}) at Netcup after {attempts} tries: {res.Message}; delete it in the CCP");
            return;
        }
        _config.Mutate(c =>
        {
            if (c.PendingDeletes.FirstOrDefault(x => x.Id == p.Id) is not { } stored) return;
            stored.Attempts = attempts;
            stored.LastError = res.Message;
            stored.NextTry = Clock() + RetryDelay(attempts);
        });
        _log.Log(LogLevel.Warn, $"netcup:{p.Zone}", $"{p.Hostname} ({p.Type}) could not be deleted at Netcup: {res.Message}; Matddns tries again");
    }

    // The TTL of the zone, for every Netcup legacy group of this account that has records in it.
    private void SaveZoneTtl(NetcupBatch b, int? ttl) =>
        _config.Mutate(c =>
        {
            foreach (var g in c.Domains.Where(g => g.Kind == DomainKind.Netcup && g.Netcup != null && NetcupClient.SameAccount(g.Netcup, b.Account)))
            {
                if (!g.Entries.Any(e => RecordWriter.ZoneAndHost(e).zone.Equals(b.Zone, StringComparison.OrdinalIgnoreCase))) continue;
                g.Zones ??= new();
                var zone = g.Zones.FirstOrDefault(z => z.Name.Equals(b.Zone, StringComparison.OrdinalIgnoreCase));
                if (zone == null) g.Zones.Add(zone = new ZoneInfo { Name = b.Zone.ToLowerInvariant() });
                zone.Ttl = ttl;
                zone.ReadAt = DateTime.UtcNow;
            }
        });

    // First source in failover order that has an address for the record type and passes all enabled reachability checks.
    private async Task<(string Value, string SourceId, int Index)?> ChooseSourceAsync(Rule rule, AppConfig cfg, DomainEntry target, CancellationToken ct)
    {
        for (var i = 0; i < rule.SourceEntryIdsInOrder.Count; i++)
        {
            var sourceId = rule.SourceEntryIdsInOrder[i];
            var resolved = _resolver.Find(cfg, sourceId);
            if (resolved == null) continue;

            // pick the address matching the record family (A=IPv4, AAAA=IPv6; CNAME uses any IP just for reachability)
            var familyIp = target.Type switch
            {
                DnsRecordType.AAAA => resolved.Entry.CurrentIpv6,
                DnsRecordType.A => resolved.Entry.CurrentIp,
                _ => resolved.Entry.CurrentIp ?? resolved.Entry.CurrentIpv6
            };
            if (string.IsNullOrWhiteSpace(familyIp)) continue; // source has no usable address for this record type

            var candidateValue = familyIp;
            if (target.Type == DnsRecordType.CNAME)
            {
                if (i >= rule.CnameTargets.Count || string.IsNullOrWhiteSpace(rule.CnameTargets[i])) continue;
                candidateValue = rule.CnameTargets[i];
            }

            if ((rule.ValidatePing || rule.ValidateTcp) && !await IsReachableAsync(rule, cfg, resolved.Entry.Label, familyIp, ct))
                continue;

            return (candidateValue, sourceId, i);
        }
        return null;
    }

    // A source is accepted only if it passes ALL enabled checks (ping and/or TCP).
    private async Task<bool> IsReachableAsync(Rule rule, AppConfig cfg, string sourceLabel, string ip, CancellationToken ct)
    {
        var reachable = (!rule.ValidatePing || await _reach.PingAsync(ip))
                        && (!rule.ValidateTcp || await _reach.TcpAsync(ip, rule.ValidationPort, ct));
        var how = string.Join("+", new[] { rule.ValidatePing ? "Ping" : null, rule.ValidateTcp ? $"TCP:{rule.ValidationPort}" : null }.Where(x => x != null));
        _log.Log(LogLevel.Debug, $"rule:{RuleDesc(rule, cfg)}", $"check {sourceLabel} {ip} ({how}) -> {(reachable ? "ok" : "fail")}");
        return reachable;
    }

    // Due when: never run yet, the periodic interval elapsed, or (OnChange) a source IP changed since the last evaluation.
    internal static bool RuleDue(Rule rule, DateTime now, string signature)
    {
        if (rule.LastRun == null) return true; // first evaluation after (re)start
        var age = (now - rule.LastRun.Value).TotalSeconds;

        // back off after an error, longer with every failure in a row, so a misconfiguration or an outage doesn't flood the DNS API
        var lastErr = rule.LastResult != null && rule.LastResult.StartsWith("err", StringComparison.OrdinalIgnoreCase);
        // once the wait is over a failed write is tried again, also for a rule without an interval whose sources did not change
        if (lastErr) return age >= RetryDelay(rule.FailCount).TotalSeconds;

        // time-driven: periodic re-check — re-validates reachability, so a source going DOWN
        // (without its IP changing) still triggers failover.
        if (rule.IntervalSeconds > 0 && age >= rule.IntervalSeconds) return true;

        // event-driven: a source IP changed since the last evaluation.
        if (rule.OnChange && signature != (rule.LastSourceSignature ?? "")) return true;

        return false;
    }

    /// <summary>The wait after the <paramref name="failures"/>-th failed write in a row: 30 s, then doubled each time, at most 30 minutes.</summary>
    internal static TimeSpan RetryDelay(int failures)
    {
        var seconds = 30.0 * Math.Pow(2, Math.Clamp(failures, 1, 16) - 1);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelaySeconds));
    }

    internal const int MaxRetryDelaySeconds = 1800;


    private static string RuleDesc(Rule rule, AppConfig cfg)
    {
        var dg = cfg.Domains.FirstOrDefault(d => d.Id == rule.DomainGroupId);
        var de = dg?.Entries.FirstOrDefault(e => e.Id == rule.DomainEntryId);
        var act = (de?.Type ?? DnsRecordType.A).ToString();
        var host = de?.Hostname ?? rule.Id[..Math.Min(8, rule.Id.Length)];
        return $"{act} {host}";
    }
}
