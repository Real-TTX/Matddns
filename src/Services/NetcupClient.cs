using System.Net.Http.Json;
using System.Text.Json;
using Matddns.Models;

namespace Matddns.Services;

/// <summary>A DNS record of a Netcup zone as <c>infoDnsRecords</c> lists it.</summary>
public sealed record NetcupRecord(string Id, string Hostname, string Type, string Priority, string Destination);

/// <summary>A record one pass wants in a zone: its name in the zone (<c>@</c>, <c>home</c>), type and value; created only with <paramref name="AllowCreate"/>.</summary>
public sealed record NetcupWrite(string Host, string Type, string Destination, bool AllowCreate);

/// <summary>A record Matddns created and now deletes: its id at Netcup and the name and type it had (a record that changed since is left alone).</summary>
public sealed record NetcupRemoval(string RecordId, string Host, string Type);

/// <summary>What became of one <see cref="NetcupWrite"/>: <paramref name="Changed"/> when a record was written, <paramref name="CreatedId"/> when Matddns created it.</summary>
public sealed record NetcupWriteResult(bool Ok, string Message, bool Changed = false, string? CreatedId = null);

/// <summary>What became of one <see cref="NetcupRemoval"/>: <paramref name="Ok"/> also when there is nothing (more) to delete.</summary>
public sealed record NetcupRemovalResult(bool Ok, string Message, bool Removed = false);

/// <summary>
/// The outcome of one session in one zone: the results in the order of the request, the TTL of the zone when it was read
/// (<paramref name="ZoneRead"/>), and <paramref name="Error"/> when the whole zone failed (login, a missing zone, no answer): then every result carries it.
/// </summary>
public sealed record NetcupZoneResult(
    string? Error,
    IReadOnlyList<NetcupWriteResult> Writes,
    IReadOnlyList<NetcupRemovalResult> Removals,
    int? Ttl,
    bool ZoneRead);

/// <summary>
/// The legacy Netcup CCP API (JSON-RPC on ccp.netcup.net; customer number, API key and API password). One zone is written in one session:
/// <c>login</c>, <c>infoDnsZone</c> (only when asked: the TTL), <c>infoDnsRecords</c>, one <c>updateDnsRecords</c> with every change of the zone
/// (none when nothing differs), <c>logout</c>. Every record with the wanted name and type gets the value, duplicates too.
/// </summary>
public class NetcupClient
{
    /// <summary>The endpoint of the CCP API.</summary>
    public const string DefaultEndpoint = "https://ccp.netcup.net/run/webservice/servers/endpoint.php?JSON";

    /// <summary>Replaces the endpoint: only for a test against a stand-in of the API, never set in production.</summary>
    public const string EndpointVariable = "MATDDNS_NETCUP_ENDPOINT";

    /// <summary>Netcup's status code of <c>infoDnsRecords</c> when it lists no records (also for a zone that is not in the account: <c>infoDnsZone</c> tells them apart).</summary>
    private const int NoRecordsStatus = 5029;

    private readonly IHttpClientFactory _http;
    private readonly string _endpoint;

    public NetcupClient(IHttpClientFactory http)
        : this(http, Environment.GetEnvironmentVariable(EndpointVariable) is { Length: > 0 } e ? e : DefaultEndpoint)
    {
    }

    public NetcupClient(IHttpClientFactory http, string endpoint)
    {
        _http = http;
        _endpoint = endpoint;
    }

    /// <summary>One answer of the API: <see cref="Ok"/> when HTTP and Netcup's <c>status</c> say success; <see cref="Transport"/> when it was no answer of Netcup at all.</summary>
    private sealed record Answer(bool Ok, bool Transport, int? StatusCode, string Message, JsonElement Data);

    private async Task<Answer> CallAsync(HttpClient client, string action, object param, CancellationToken ct)
    {
        using var resp = await client.PostAsJsonAsync(_endpoint, new { action, param }, ct);
        if (!resp.IsSuccessStatusCode) return new Answer(false, true, null, $"HTTP {(int)resp.StatusCode}", default);
        JsonDocument doc;
        try { doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct); }
        catch (JsonException) { return new Answer(false, true, null, "an answer that is not JSON", default); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new Answer(false, true, null, "an answer that is not JSON", default);
            var code = int.TryParse(Text(root, "statuscode"), out var parsed) ? parsed : (int?)null;
            var message = Text(root, "longmessage") is { Length: > 0 } lm ? lm : Text(root, "shortmessage") ?? $"{action} failed";
            var data = root.TryGetProperty("responsedata", out var rd) ? rd.Clone() : default;
            return new Answer(Text(root, "status") == "success", false, code, message, data);
        }
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    private static List<NetcupRecord>? Records(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("dnsrecords", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        return list.EnumerateArray().Select(r => new NetcupRecord(
            Text(r, "id") ?? "", Text(r, "hostname") ?? "", Text(r, "type") ?? "", Text(r, "priority") ?? "0", Text(r, "destination") ?? "")).ToList();
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static bool RateLimited(Answer a) =>
        a.Message.Contains("requests per minute", StringComparison.OrdinalIgnoreCase) || a.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);

    private const string TooMany = "Netcup: too many requests to the API; Matddns tries again later";

    private static string NoAnswer(Answer a) => $"Netcup: no valid answer from the API ({a.Message})";

    private static string LoginError(Answer a) =>
        a.Transport ? NoAnswer(a) : RateLimited(a) ? TooMany : "Netcup: login failed (wrong customer number, API key or API password)";

    private static string ZoneError(string zone, Answer a) =>
        a.Transport ? NoAnswer(a) : RateLimited(a) ? TooMany : $"Netcup: the zone {zone} is not in this account";

    private static string Unreachable(Exception ex) => ex is OperationCanceledException
        ? "Netcup: no answer from the API within 30 seconds"
        : $"Netcup: the API cannot be reached ({ex.Message})";

    // A fault of the connection (not a cancellation by the caller) ends the session with a plain error instead of an exception.
    private static bool Transport(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static NetcupZoneResult Failed(string error, IReadOnlyList<NetcupWrite> writes, IReadOnlyList<NetcupRemoval> removals, int? ttl = null) =>
        new(error, writes.Select(_ => new NetcupWriteResult(false, error)).ToList(), removals.Select(_ => new NetcupRemovalResult(false, error)).ToList(), ttl, false);

    /// <summary>
    /// Brings the records of <paramref name="zone"/> to what <paramref name="writes"/> want and deletes <paramref name="removals"/>, in one session.
    /// With <paramref name="readZone"/> it reads the zone's TTL too (<c>infoDnsZone</c>; nothing of the zone itself is ever changed). Nothing asked: no call at all.
    /// </summary>
    public async Task<NetcupZoneResult> SyncZoneAsync(
        NetcupSettings cfg, string zone, IReadOnlyList<NetcupWrite> writes, IReadOnlyList<NetcupRemoval> removals, bool readZone, CancellationToken ct)
    {
        if (writes.Count == 0 && removals.Count == 0 && !readZone)
            return new NetcupZoneResult(null, [], [], null, false);

        var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);

        Answer login;
        try { login = await CallAsync(client, "login", new { customernumber = cfg.CustomerNumber, apikey = cfg.ApiKey, apipassword = cfg.ApiPassword }, ct); }
        catch (Exception ex) when (Transport(ex, ct)) { return Failed(Unreachable(ex), writes, removals); }
        var sid = Text(login.Data, "apisessionid");
        if (!login.Ok || string.IsNullOrEmpty(sid)) return Failed(LoginError(login), writes, removals);

        try
        {
            var param = new { domainname = zone, customernumber = cfg.CustomerNumber, apikey = cfg.ApiKey, apisessionid = sid };

            int? ttl = null;
            var zoneRead = false;
            async Task<string?> ReadZoneAsync()
            {
                var z = await CallAsync(client, "infoDnsZone", param, ct);
                if (!z.Ok) return ZoneError(zone, z);
                zoneRead = true;
                ttl = int.TryParse(Text(z.Data, "ttl"), out var t) ? t : null;
                return null;
            }

            if (readZone && await ReadZoneAsync() is { } zoneError) return Failed(zoneError, writes, removals);

            var info = await CallAsync(client, "infoDnsRecords", param, ct);
            List<NetcupRecord> records;
            if (info.Ok)
                records = Records(info.Data) ?? [];
            else
            {
                if (!zoneRead && await ReadZoneAsync() is { } missing) return Failed(missing, writes, removals);
                if (info.Transport || info.StatusCode != NoRecordsStatus)
                    return Failed(info.Transport ? NoAnswer(info) : RateLimited(info) ? TooMany : $"Netcup: the records of {zone} cannot be read ({info.Message})",
                        writes, removals, ttl);
                records = []; // the zone is there and has no records yet
            }

            // ---- what changes
            var changes = new List<object>();
            var writeResults = new NetcupWriteResult?[writes.Count];
            var creates = new List<int>();
            var updated = new List<int>();
            var planned = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // host|type -> the first write that wants it
            for (var i = 0; i < writes.Count; i++)
            {
                var w = writes[i];
                var key = $"{w.Host}|{w.Type}";
                if (planned.TryGetValue(key, out var first))
                {
                    if (writes[first].Destination != w.Destination)
                        writeResults[i] = new NetcupWriteResult(false, $"Netcup: two rules want different values for {w.Host} {w.Type} in {zone}");
                    continue; // the same value: shares the result of the first (below)
                }
                planned[key] = i;

                var matches = records.Where(r => Same(r.Hostname, w.Host) && Same(r.Type, w.Type)).ToList();
                if (matches.Count == 0)
                {
                    if (!w.AllowCreate)
                    {
                        writeResults[i] = new NetcupWriteResult(false,
                            $"Netcup: the record {w.Host} {w.Type} does not exist in {zone} (create it at Netcup, or allow Matddns to create records in the domain group)");
                        continue;
                    }
                    creates.Add(i);
                    changes.Add(new { hostname = w.Host, type = w.Type, priority = "0", destination = w.Destination, deleterecord = false, state = "yes" });
                    continue;
                }

                // every record with this name and type gets the value, also a duplicate behind one that already has it
                var stale = matches.Where(r => r.Destination != w.Destination).ToList();
                if (stale.Count == 0)
                {
                    writeResults[i] = new NetcupWriteResult(true, $"unchanged ({w.Host} {w.Type} {w.Destination})");
                    continue;
                }
                foreach (var r in stale)
                    changes.Add(new { id = r.Id, hostname = r.Hostname, type = r.Type, priority = r.Priority, destination = w.Destination, deleterecord = false, state = "yes" });
                updated.Add(i);
            }

            var removalResults = new NetcupRemovalResult?[removals.Count];
            var deleting = new List<int>();
            for (var i = 0; i < removals.Count; i++)
            {
                var rm = removals[i];
                var rec = records.FirstOrDefault(r => r.Id == rm.RecordId);
                if (rec == null)
                    removalResults[i] = new NetcupRemovalResult(true, $"{rm.Host} {rm.Type} is no longer at Netcup");
                else if (!Same(rec.Hostname, rm.Host) || !Same(rec.Type, rm.Type))
                    removalResults[i] = new NetcupRemovalResult(true, $"left alone: the record is now {rec.Hostname} {rec.Type} (changed at Netcup)");
                else if (planned.ContainsKey($"{rec.Hostname}|{rec.Type}"))
                    removalResults[i] = new NetcupRemovalResult(true, $"kept: {rec.Hostname} {rec.Type} is still wanted");
                else
                {
                    changes.Add(new { id = rec.Id, hostname = rec.Hostname, type = rec.Type, priority = rec.Priority, destination = rec.Destination, deleterecord = true, state = "yes" });
                    deleting.Add(i);
                }
            }

            // ---- one update for the whole zone
            if (changes.Count > 0)
            {
                var upd = await CallAsync(client, "updateDnsRecords", new
                {
                    domainname = zone,
                    customernumber = cfg.CustomerNumber,
                    apikey = cfg.ApiKey,
                    apisessionid = sid,
                    dnsrecordset = new { dnsrecords = changes }
                }, ct);
                if (!upd.Ok)
                {
                    var error = upd.Transport ? NoAnswer(upd) : RateLimited(upd) ? TooMany : $"Netcup: the change was refused ({upd.Message})";
                    foreach (var i in updated.Concat(creates)) writeResults[i] = new NetcupWriteResult(false, error);
                    foreach (var i in deleting) removalResults[i] = new NetcupRemovalResult(false, error);
                }
                else
                {
                    foreach (var i in updated)
                    {
                        var w = writes[i];
                        var count = records.Count(r => Same(r.Hostname, w.Host) && Same(r.Type, w.Type) && r.Destination != w.Destination);
                        writeResults[i] = new NetcupWriteResult(true, $"updated {w.Host} {w.Type} -> {w.Destination}{(count > 1 ? $" ({count} records)" : "")}", Changed: true);
                    }
                    foreach (var i in deleting)
                        removalResults[i] = new NetcupRemovalResult(true, $"deleted {removals[i].Host} {removals[i].Type}", Removed: true);

                    if (creates.Count > 0)
                    {
                        // The answer lists the records of the zone after the change; a new one has an id that was not there before.
                        var after = Records(upd.Data);
                        if (after == null || after.Count == 0)
                        {
                            var again = await CallAsync(client, "infoDnsRecords", param, ct);
                            after = again.Ok ? Records(again.Data) ?? [] : [];
                        }
                        var known = records.Select(r => r.Id).ToHashSet();
                        foreach (var i in creates)
                        {
                            var w = writes[i];
                            var made = after.FirstOrDefault(r => !known.Contains(r.Id) && Same(r.Hostname, w.Host) && Same(r.Type, w.Type) && r.Destination == w.Destination);
                            if (made != null) known.Add(made.Id);
                            writeResults[i] = new NetcupWriteResult(true, $"created {w.Host} {w.Type} -> {w.Destination}", Changed: true, CreatedId: made?.Id);
                        }
                    }
                }
            }

            // a second write of the same record with the same value shares the result of the first (but did not create anything itself)
            for (var i = 0; i < writes.Count; i++)
                writeResults[i] ??= writeResults[planned[$"{writes[i].Host}|{writes[i].Type}"]]! with { CreatedId = null };

            return new NetcupZoneResult(null, writeResults.Select(r => r!).ToList(), removalResults.Select(r => r!).ToList(), ttl, zoneRead);
        }
        catch (Exception ex) when (Transport(ex, ct)) { return Failed(Unreachable(ex), writes, removals); }
        finally
        {
            await LogoutAsync(client, cfg, sid);
        }
    }

    private async Task LogoutAsync(HttpClient client, NetcupSettings cfg, string sid)
    {
        // also after the caller was cancelled: a session left open counts against Netcup's limits
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await CallAsync(client, "logout", new { customernumber = cfg.CustomerNumber, apikey = cfg.ApiKey, apisessionid = sid }, cts.Token); }
        catch (Exception) { /* the session ends by itself at Netcup */ }
    }

    /// <summary>Sets one record (the dynamic receiver): a session for this record alone, with the rules of <see cref="SyncZoneAsync"/>.</summary>
    public async Task<(bool ok, string message)> UpdateRecordAsync(
        NetcupSettings cfg,
        string domain,
        string hostname,
        string recordType,
        string destination,
        bool allowCreate,
        CancellationToken ct)
    {
        var result = await SyncZoneAsync(cfg, domain, [new NetcupWrite(hostname, recordType, destination, allowCreate)], [], false, ct);
        var write = result.Writes[0];
        return (write.Ok, write.Message);
    }

    /// <summary>Two settings that open the same account (the same session may write for both).</summary>
    public static bool SameAccount(NetcupSettings a, NetcupSettings b) =>
        a.CustomerNumber.Trim() == b.CustomerNumber.Trim() && a.ApiKey == b.ApiKey && a.ApiPassword == b.ApiPassword;

    public static (string Domain, string Host) SplitHostname(string fqdn)
    {
        var parts = fqdn.Split('.');
        if (parts.Length <= 2) return (fqdn, "@");
        var domain = string.Join('.', parts[^2..]);
        var host = string.Join('.', parts[..^2]);
        return (domain, host);
    }
}
