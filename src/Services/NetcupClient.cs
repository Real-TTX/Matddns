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
/// (none when nothing differs; the deletes first, each change again on its own when Netcup refuses them together), <c>logout</c>. Duplicates of a
/// record get the value while they all hold one; a set with different values (round robin) is left alone.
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
    /// The deletes go first in the update (a CNAME can then take the place of an A record that goes); when Netcup refuses the update, every
    /// change is sent again on its own in the same session, so one record Netcup does not take does not hold up the others.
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
            var records = info.Ok ? Records(info.Data) : null;
            if (records == null)
            {
                // No list of records. Only Netcup's "no records" (5029) for a zone that is there means an empty zone; anything else (a success
                // without a list too) is no picture of the zone to build on: read as empty it would create duplicates and take a record of the
                // owner for one Matddns created.
                if (info.Transport) return Failed(NoAnswer(info), writes, removals, ttl);
                if (RateLimited(info)) return Failed(TooMany, writes, removals, ttl);
                if (!info.Ok && !zoneRead && await ReadZoneAsync() is { } missing) return Failed(missing, writes, removals);
                if (info.StatusCode != NoRecordsStatus)
                    return Failed(info.Ok
                        ? $"Netcup: the records of {zone} cannot be read (the answer has no list of records)"
                        : $"Netcup: the records of {zone} cannot be read ({info.Message})", writes, removals, ttl);
                if (!zoneRead && await ReadZoneAsync() is { } gone) return Failed(gone, writes, removals);
                records = []; // the zone is there and has no records yet
            }

            // ---- what changes: one change per write or removal (an update holds every duplicate of the record)
            var writeResults = new NetcupWriteResult?[writes.Count];
            var removalResults = new NetcupRemovalResult?[removals.Count];
            var deletes = new List<Change>();
            var updates = new List<Change>();
            var creates = new List<Change>();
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
                    creates.Add(new Change(ChangeKind.Create, i,
                        [new { hostname = w.Host, type = w.Type, priority = "0", destination = w.Destination, deleterecord = false, state = "yes" }]));
                    continue;
                }

                // Duplicates are written only while they all hold one value; different values are a set the owner keeps (round robin): left alone.
                var values = matches.Select(r => r.Destination).Distinct(StringComparer.Ordinal).Count();
                if (values > 1)
                {
                    writeResults[i] = new NetcupWriteResult(false, $"Netcup: several {w.Type} records for {w.Host} with different values; Matddns leaves them");
                    continue;
                }
                if (matches[0].Destination == w.Destination)
                {
                    writeResults[i] = new NetcupWriteResult(true, $"unchanged ({w.Host} {w.Type} {w.Destination})");
                    continue;
                }
                updates.Add(new Change(ChangeKind.Update, i, matches
                    .Select(r => (object)new { id = r.Id, hostname = r.Hostname, type = r.Type, priority = r.Priority, destination = w.Destination, deleterecord = false, state = "yes" })
                    .ToList()));
            }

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
                    deletes.Add(new Change(ChangeKind.Delete, i,
                        [new { id = rec.Id, hostname = rec.Hostname, type = rec.Type, priority = rec.Priority, destination = rec.Destination, deleterecord = true, state = "yes" }]));
            }

            // ---- the deletes first, then the updates and the new records
            var changes = deletes.Concat(updates).Concat(creates).ToList();
            var known = records.Select(r => r.Id).ToHashSet(); // a record Matddns created is one whose id was not there before

            async Task<Answer> SendAsync(IEnumerable<Change> part) => await CallAsync(client, "updateDnsRecords", new
            {
                domainname = zone,
                customernumber = cfg.CustomerNumber,
                apikey = cfg.ApiKey,
                apisessionid = sid,
                dnsrecordset = new { dnsrecords = part.SelectMany(c => c.Records).ToList() }
            }, ct);

            async Task SucceededAsync(IReadOnlyList<Change> done, Answer upd)
            {
                List<NetcupRecord>? after = null;
                foreach (var c in done)
                {
                    switch (c.Kind)
                    {
                        case ChangeKind.Delete:
                            removalResults[c.Index] = new NetcupRemovalResult(true, $"deleted {removals[c.Index].Host} {removals[c.Index].Type}", Removed: true);
                            break;
                        case ChangeKind.Update:
                        {
                            var w = writes[c.Index];
                            writeResults[c.Index] = new NetcupWriteResult(true,
                                $"updated {w.Host} {w.Type} -> {w.Destination}{(c.Records.Count > 1 ? $" ({c.Records.Count} records)" : "")}", Changed: true);
                            break;
                        }
                        case ChangeKind.Create:
                        {
                            // The answer lists the records of the zone after the change (else they are read again); the new one has an id that was not there before.
                            if (after == null)
                            {
                                after = Records(upd.Data);
                                if (after == null || after.Count == 0)
                                {
                                    var again = await CallAsync(client, "infoDnsRecords", param, ct);
                                    after = again.Ok ? Records(again.Data) ?? [] : [];
                                }
                            }
                            var w = writes[c.Index];
                            var made = after.FirstOrDefault(r => !known.Contains(r.Id) && Same(r.Hostname, w.Host) && Same(r.Type, w.Type) && r.Destination == w.Destination);
                            if (made != null) known.Add(made.Id);
                            writeResults[c.Index] = new NetcupWriteResult(true, $"created {w.Host} {w.Type} -> {w.Destination}", Changed: true, CreatedId: made?.Id);
                            break;
                        }
                    }
                }
            }

            void Fail(Change c, string error)
            {
                if (c.Kind == ChangeKind.Delete) removalResults[c.Index] = new NetcupRemovalResult(false, error);
                else writeResults[c.Index] = new NetcupWriteResult(false, error);
            }

            static bool Retryable(Answer a) => !a.Transport && !RateLimited(a);

            string Refused(Answer a) => a.Transport ? NoAnswer(a) : RateLimited(a) ? TooMany : $"Netcup: the change was refused ({a.Message})";

            if (changes.Count > 0)
            {
                var upd = await SendAsync(changes);
                if (upd.Ok) await SucceededAsync(changes, upd);
                else if (changes.Count == 1 || !Retryable(upd))
                    foreach (var c in changes) Fail(c, Refused(upd));
                else
                {
                    // one change Netcup does not take must not hold up the others: each on its own, in the same order and session
                    for (var n = 0; n < changes.Count; n++)
                    {
                        var c = changes[n];
                        var one = await SendAsync([c]);
                        if (one.Ok) { await SucceededAsync([c], one); continue; }
                        Fail(c, Refused(one));
                        if (Retryable(one)) continue;
                        foreach (var rest in changes.Skip(n + 1)) Fail(rest, Refused(one)); // no answer or too many requests: the rest waits for the next pass
                        break;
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

    private enum ChangeKind { Delete, Update, Create }

    /// <summary>One change of a zone: the records it sends (an update every duplicate of its record) and the write or removal it is the result of.</summary>
    private sealed record Change(ChangeKind Kind, int Index, List<object> Records);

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

    /// <summary>Two settings of the same customer at Netcup (a zone belongs to one customer, whichever API key or password opens it).</summary>
    public static bool SameCustomer(NetcupSettings a, NetcupSettings b) =>
        a.CustomerNumber.Trim().Length > 0 && a.CustomerNumber.Trim() == b.CustomerNumber.Trim();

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
