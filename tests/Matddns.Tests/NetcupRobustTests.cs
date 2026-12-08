using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Matddns.Models;
using Matddns.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Matddns.Tests;

/// <summary>
/// A stand-in of the Netcup CCP API (JSON-RPC): one account, its zones with their records and TTL, the actions it was asked (in order) and the
/// records it was sent. <see cref="Before"/> runs before an action is answered (to hold a pass or let it be cancelled).
/// </summary>
internal sealed class FakeNetcup : HttpMessageHandler
{
    public const string Customer = "12345";
    public const string Key = "api-key";
    public const string Password = "api-password";

    public sealed class Record
    {
        public string Id { get; set; } = "";
        public string Hostname { get; set; } = "";
        public string Type { get; set; } = "A";
        public string Priority { get; set; } = "0";
        public string Destination { get; set; } = "";
    }

    private int _nextId = 1000;
    private int _sessions;
    private int _open;
    public Dictionary<string, List<Record>> Zones { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Ttl { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Actions { get; } = new();
    public List<JsonObject> Updates { get; } = new();
    public Func<string, CancellationToken, Task>? Before { get; set; }

    /// <summary>infoDnsRecords answers success without a list of records (an answer Netcup should not give, but might).</summary>
    public bool NoRecordList { get; set; }

    /// <summary>A record of an update that Netcup refuses: then the whole update is refused and nothing changes.</summary>
    public Func<JsonObject, bool>? Refuse { get; set; }

    /// <summary>The most sessions that were open at the same time.</summary>
    public int MostOpen { get; private set; }

    public FakeNetcup Zone(string zone, int ttl = 300, params (string Host, string Type, string Destination)[] records)
    {
        Zones[zone] = records.Select(r => new Record { Id = (_nextId++).ToString(), Hostname = r.Host, Type = r.Type, Destination = r.Destination }).ToList();
        Ttl[zone] = ttl;
        return this;
    }

    public List<Record> In(string zone) => Zones[zone];

    public int Count(string action) => Actions.Count(a => a == action);

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(int code, string shortMessage, string longMessage) =>
        Json(new { status = "error", statuscode = code, shortmessage = shortMessage, longmessage = longMessage, responsedata = "" });

    private static HttpResponseMessage Success(object? data = null) =>
        Json(new { status = "success", statuscode = 2000, shortmessage = "ok", longmessage = "", responsedata = data ?? "" });

    private static object Set(List<Record> records) => new
    {
        dnsrecords = records.Select(r => new { id = r.Id, hostname = r.Hostname, type = r.Type, priority = r.Priority, destination = r.Destination, deleterecord = false, state = "yes" })
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.RequestUri!.Host.Contains("netcup", StringComparison.OrdinalIgnoreCase))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        var action = body["action"]!.GetValue<string>();
        var p = body["param"]!.AsObject();
        lock (Actions) Actions.Add(action);
        if (Before != null) await Before(action, cancellationToken);

        lock (Zones)
        {
            switch (action)
            {
                case "login":
                    if ((string?)p["customernumber"] != Customer || (string?)p["apikey"] != Key || (string?)p["apipassword"] != Password)
                        return Error(4013, "Validation Error.", "The login failed: wrong customer number, API key or API password.");
                    _open++;
                    MostOpen = Math.Max(MostOpen, _open);
                    return Success(new { apisessionid = $"SID{++_sessions}" });
                case "logout":
                    _open--;
                    return Success();
            }

            var zone = (string?)p["domainname"] ?? "";
            switch (action)
            {
                case "infoDnsZone":
                    return Zones.ContainsKey(zone)
                        ? Success(new { name = zone, ttl = Ttl[zone].ToString(), serial = "2026120801", refresh = "28800", retry = "7200", expire = "1209600", dnssecstatus = false })
                        : Error(5029, "Can not get DNS zone.", "Domain not found.");
                case "infoDnsRecords":
                    if (NoRecordList && Zones.ContainsKey(zone)) return Success(new { });
                    // Netcup answers the same for a zone without records and for one that is not in the account
                    return Zones.TryGetValue(zone, out var list) && list.Count > 0
                        ? Success(Set(list))
                        : Error(5029, "Can not get DNS records for zone.", "Domain not found.");
                case "updateDnsRecords":
                    if (!Zones.TryGetValue(zone, out var records)) return Error(5029, "Can not update records.", "Domain not found.");
                    Updates.Add(p.DeepClone().AsObject());
                    // applied in the order sent, all or nothing; a CNAME cannot stand beside another record of its name (as in DNS)
                    var work = records.Select(x => new Record { Id = x.Id, Hostname = x.Hostname, Type = x.Type, Priority = x.Priority, Destination = x.Destination }).ToList();
                    var nextId = _nextId;
                    foreach (var r in p["dnsrecordset"]!["dnsrecords"]!.AsArray().Select(n => n!.AsObject()))
                    {
                        if (Refuse?.Invoke(r) == true) return Error(4013, "Validation Error.", $"The record {(string?)r["hostname"]} is not valid.");
                        var id = (string?)r["id"];
                        var existing = id == null ? null : work.FirstOrDefault(x => x.Id == id);
                        if (r["deleterecord"]!.GetValue<bool>()) { if (existing != null) work.Remove(existing); continue; }
                        var host = (string)r["hostname"]!;
                        var type = (string)r["type"]!;
                        if (work.Any(x => x != existing && x.Hostname == host && (x.Type == "CNAME" || type == "CNAME")))
                            return Error(4013, "Validation Error.", $"A CNAME record cannot be beside another record of {host}.");
                        if (existing == null)
                            work.Add(new Record { Id = (nextId++).ToString(), Hostname = host, Type = type, Priority = (string?)r["priority"] ?? "0", Destination = (string)r["destination"]! });
                        else
                            existing.Destination = (string)r["destination"]!;
                    }
                    _nextId = nextId;
                    records.Clear();
                    records.AddRange(work);
                    return Success(Set(records));
                default:
                    return Error(4001, "Unknown action.", action);
            }
        }
    }
}

/// <summary>A test environment with a static source and a Netcup legacy group (its records bound by rules), and the updater over <see cref="FakeNetcup"/>.</summary>
internal sealed class NetcupSetup : IDisposable
{
    public const string Ipv4 = "203.0.113.5";
    public const string Ipv6 = "2001:db8::5";

    public TestEnvironment Env { get; } = new();
    public FakeNetcup Api { get; }
    public UpdaterService Updater { get; }
    public SourceGroup Source { get; }
    public DomainGroup Group { get; }

    public NetcupSetup(FakeNetcup api, bool allowCreate = false, string customer = FakeNetcup.Customer)
    {
        Api = api;
        Updater = TestUpdater.Create(Env, api);
        Source = new SourceGroup
        {
            Name = "Office", Kind = SourceKind.Static, Static = new StaticSettings { Ip = Ipv4, Ipv6 = Ipv6 },
            Entries = { new SourceEntry { Label = "Static IP", CurrentIp = Ipv4, CurrentIpv6 = Ipv6, LastChecked = DateTime.UtcNow } }
        };
        Group = new DomainGroup
        {
            Name = "Netcup", Kind = DomainKind.Netcup,
            Netcup = new NetcupSettings { CustomerNumber = customer, ApiKey = FakeNetcup.Key, ApiPassword = FakeNetcup.Password, AllowDynamic = allowCreate },
        };
        Env.Config.Mutate(c => { c.Sources.Add(Source); c.Domains.Add(Group); });
    }

    /// <summary>A record of the group with a rule that writes the source's address into it; returns the ids.</summary>
    public (string EntryId, string RuleId) Bind(string record, string zone = "example.org", DnsRecordType type = DnsRecordType.A)
    {
        var entry = new DomainEntry { Hostname = record == "@" ? zone : $"{record}.{zone}", Type = type, RecordName = record, Domain = zone };
        var rule = new Rule { DomainGroupId = Group.Id, DomainEntryId = entry.Id, SourceEntryIdsInOrder = { Source.Entries[0].Id }, CnameTargets = { "" } };
        Env.Config.Mutate(c =>
        {
            c.Domains.Single(g => g.Id == Group.Id).Entries.Add(entry);
            c.Rules.Add(rule);
        });
        return (entry.Id, rule.Id);
    }

    public Rule Rule(string id) => Env.Config.Read(c => c.Rules.Single(r => r.Id == id));

    public DomainEntry? Entry(string id) => Env.Config.Read(c => c.Domains.SelectMany(g => g.Entries).FirstOrDefault(e => e.Id == id));

    public Task RunAsync() => Updater.RunNowAsync(CancellationToken.None);

    public void Dispose() => Env.Dispose();
}

public class NetcupRobustTests
{
    private static FakeNetcup Api(params (string Host, string Type, string Destination)[] records) =>
        new FakeNetcup().Zone("example.org", 300, records);

    [Fact]
    public async Task Several_records_of_one_zone_are_written_in_one_session()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1"), ("www", "A", "198.51.100.1"), ("vpn", "AAAA", "2001:db8::1"), ("mail", "A", "192.0.2.25")));
        var home = s.Bind("home");
        var www = s.Bind("www");
        var vpn = s.Bind("vpn", type: DnsRecordType.AAAA);

        await s.RunAsync();

        Assert.Equal(["login", "infoDnsZone", "infoDnsRecords", "updateDnsRecords", "logout"], s.Api.Actions);
        Assert.Equal(3, s.Api.Updates.Single()["dnsrecordset"]!["dnsrecords"]!.AsArray().Count);
        var records = s.Api.In("example.org");
        Assert.Equal(NetcupSetup.Ipv4, records.Single(r => r.Hostname == "home").Destination);
        Assert.Equal(NetcupSetup.Ipv4, records.Single(r => r.Hostname == "www").Destination);
        Assert.Equal(NetcupSetup.Ipv6, records.Single(r => r.Hostname == "vpn").Destination);
        Assert.Equal("192.0.2.25", records.Single(r => r.Hostname == "mail").Destination); // not a record of a rule: untouched
        foreach (var (_, ruleId) in new[] { home, www, vpn })
        {
            var rule = s.Rule(ruleId);
            Assert.StartsWith("ok: updated", rule.LastResult);
            Assert.Null(rule.LastError);
        }
    }

    [Fact]
    public async Task Unchanged_records_cause_no_call()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1"), ("www", "A", NetcupSetup.Ipv4)));
        s.Bind("home");
        var www = s.Bind("www");

        await s.RunAsync();
        Assert.StartsWith("ok: unchanged", s.Rule(www.RuleId).LastResult);
        s.Api.Actions.Clear();

        await s.RunAsync(); // the values did not change and the zone was checked within the hour
        await s.RunAsync();

        Assert.Empty(s.Api.Actions);
    }

    [Fact]
    public async Task Duplicates_with_one_value_all_get_the_new_one()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1"), ("home", "A", "198.51.100.1")));
        var (_, ruleId) = s.Bind("home");

        await s.RunAsync();

        Assert.All(s.Api.In("example.org"), r => Assert.Equal(NetcupSetup.Ipv4, r.Destination));
        Assert.Equal(2, s.Api.Updates.Single()["dnsrecordset"]!["dnsrecords"]!.AsArray().Count);
        Assert.Equal($"ok: updated home A -> {NetcupSetup.Ipv4} (2 records)", s.Rule(ruleId).LastResult);
    }

    [Fact]
    public async Task A_created_record_is_deleted_when_its_entry_leaves_the_group()
    {
        using var s = new NetcupSetup(Api(("mail", "A", "192.0.2.25")), allowCreate: true);
        var (entryId, ruleId) = s.Bind("home");

        await s.RunAsync();
        var created = s.Api.In("example.org").Single(r => r.Hostname == "home");
        var entry = s.Entry(entryId)!;
        Assert.Equal(created.Id, entry.ProviderRecordId);
        Assert.True(entry.CreatedByMatddns);
        Assert.StartsWith("ok: created", s.Rule(ruleId).LastResult);

        // removed as the page of the group does: the record and its rule
        s.Env.Config.Mutate(c =>
        {
            c.Domains.Single().Entries.RemoveAll(e => e.Id == entryId);
            c.Rules.RemoveAll(r => r.DomainEntryId == entryId);
        });
        Assert.Equal(created.Id, s.Env.Config.Read(c => c.PendingDeletes.Single().RecordId));

        s.Api.Actions.Clear();
        s.Updater.Clock = () => DateTime.UtcNow + OwnedRecords.Grace + TimeSpan.FromMinutes(1); // it stayed away for the hour
        await s.RunAsync();

        Assert.DoesNotContain(s.Api.In("example.org"), r => r.Hostname == "home");
        Assert.Contains(s.Api.In("example.org"), r => r.Hostname == "mail"); // never one Matddns did not create
        Assert.Equal(["login", "infoDnsZone", "infoDnsRecords", "updateDnsRecords", "logout"], s.Api.Actions); // an hour later the zone's check is due too
        var sent = s.Api.Updates.Last()["dnsrecordset"]!["dnsrecords"]!.AsArray().Single()!;
        Assert.True(sent["deleterecord"]!.GetValue<bool>());
        Assert.Equal(created.Id, (string?)sent["id"]);
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
    }

    [Fact]
    public async Task Deleting_the_group_deletes_the_records_Matddns_created_in_it()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        s.Bind("home");
        s.Bind("www");
        await s.RunAsync();
        Assert.Equal(2, s.Api.In("example.org").Count);

        s.Env.Config.Mutate(c => { c.Domains.Clear(); c.Rules.Clear(); });
        Assert.Equal(2, s.Env.Config.Read(c => c.PendingDeletes.Count));
        s.Updater.Clock = () => DateTime.UtcNow + OwnedRecords.Grace + TimeSpan.FromMinutes(1);
        await s.RunAsync();

        Assert.Empty(s.Api.In("example.org"));
        Assert.Equal(2, s.Api.Count("updateDnsRecords")); // one created both, one deleted both
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
    }

    [Fact]
    public async Task A_record_Matddns_did_not_create_is_never_deleted()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1")), allowCreate: true);
        var (entryId, _) = s.Bind("home");
        await s.RunAsync();
        Assert.Null(s.Entry(entryId)!.ProviderRecordId); // it was there before: updated, not created

        s.Env.Config.Mutate(c =>
        {
            c.Domains.Single().Entries.Clear();
            c.Rules.Clear();
        });
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
        s.Api.Actions.Clear();
        await s.RunAsync();

        Assert.Empty(s.Api.Actions);
        Assert.Equal(NetcupSetup.Ipv4, s.Api.In("example.org").Single(r => r.Hostname == "home").Destination);
    }

    [Fact]
    public async Task A_type_change_deletes_the_old_record_Matddns_created()
    {
        using var s = new NetcupSetup(Api(("mail", "A", "192.0.2.25")), allowCreate: true);
        var (entryId, _) = s.Bind("home");
        await s.RunAsync();
        var oldId = s.Api.In("example.org").Single(r => r.Hostname == "home" && r.Type == "A").Id;

        // as the engine API does with an entry it matched by id: the same entry, now AAAA
        s.Env.Config.Mutate(c => c.Domains.Single().Entries.Single(e => e.Id == entryId).Type = DnsRecordType.AAAA);
        var entry = s.Entry(entryId)!;
        Assert.Null(entry.ProviderRecordId);
        Assert.False(entry.CreatedByMatddns);
        Assert.Equal(oldId, s.Env.Config.Read(c => c.PendingDeletes.Single().RecordId));

        await s.RunAsync();

        var records = s.Api.In("example.org");
        Assert.DoesNotContain(records, r => r.Hostname == "home" && r.Type == "A");
        var aaaa = records.Single(r => r.Hostname == "home" && r.Type == "AAAA");
        Assert.Equal(NetcupSetup.Ipv6, aaaa.Destination);
        Assert.Equal(aaaa.Id, s.Entry(entryId)!.ProviderRecordId);
        Assert.Contains(records, r => r.Hostname == "mail");
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
    }

    [Fact]
    public async Task The_hourly_check_writes_a_record_that_was_changed_by_hand()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1")));
        var (_, ruleId) = s.Bind("home");
        var now = DateTime.UtcNow;
        s.Updater.Clock = () => now;
        await s.RunAsync();

        s.Api.In("example.org").Single().Destination = "192.0.2.99"; // changed in the CCP
        s.Api.Actions.Clear();
        now = now.AddMinutes(59);
        await s.RunAsync();
        Assert.Empty(s.Api.Actions); // within the hour Matddns trusts what it wrote

        now = now.AddMinutes(2);
        await s.RunAsync();

        Assert.Equal(["login", "infoDnsZone", "infoDnsRecords", "updateDnsRecords", "logout"], s.Api.Actions);
        Assert.Equal(NetcupSetup.Ipv4, s.Api.In("example.org").Single().Destination);
        Assert.Contains("changed at Netcup", s.Rule(ruleId).LastResult);
        Assert.Null(s.Rule(ruleId).LastError);
    }

    [Fact]
    public async Task The_zone_ttl_is_read_and_kept_with_the_group()
    {
        using var s = new NetcupSetup(new FakeNetcup().Zone("example.org", 86400, ("home", "A", "198.51.100.1")));
        s.Bind("home");

        await s.RunAsync();

        var zone = s.Env.Config.Read(c => c.Domains.Single().Zones!.Single());
        Assert.Equal("example.org", zone.Name);
        Assert.Equal(86400, zone.Ttl);
        Assert.Equal(1, s.Api.Count("infoDnsZone"));
    }

    [Fact]
    public async Task A_failed_login_says_so_in_plain_words()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1")), customer: "99999");
        var (_, ruleId) = s.Bind("home");

        await s.RunAsync();

        var rule = s.Rule(ruleId);
        Assert.Equal("Netcup: login failed (wrong customer number, API key or API password)", rule.LastError);
        Assert.StartsWith("err:", rule.LastResult);
        Assert.Equal(1, rule.FailCount);
    }

    [Fact]
    public async Task A_zone_that_is_not_in_the_account_says_so_and_an_empty_one_is_filled()
    {
        using var s = new NetcupSetup(new FakeNetcup().Zone("empty.org"), allowCreate: true);
        var (_, missing) = s.Bind("home", zone: "example.org");
        var (_, empty) = s.Bind("home", zone: "empty.org");

        await s.RunAsync();

        Assert.Equal("Netcup: the zone example.org is not in this account", s.Rule(missing).LastError);
        Assert.Null(s.Rule(empty).LastError);
        Assert.Equal(NetcupSetup.Ipv4, s.Api.In("empty.org").Single().Destination);
    }

    [Fact]
    public async Task A_success_clears_the_last_error()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1")), customer: "99999");
        var (_, ruleId) = s.Bind("home");
        await s.RunAsync();
        Assert.NotNull(s.Rule(ruleId).LastError);

        s.Env.Config.Mutate(c => c.Domains.Single().Netcup!.CustomerNumber = FakeNetcup.Customer);
        await s.RunAsync();

        Assert.Null(s.Rule(ruleId).LastError);
        Assert.StartsWith("ok:", s.Rule(ruleId).LastResult);
    }

    [Fact]
    public async Task A_check_that_failed_is_tried_again_after_five_minutes_not_an_hour()
    {
        var api = new FakeNetcup().Zone("example.org", 7200, ("home", "A", "198.51.100.1"));
        var down = true;
        api.Before = (_, _) => down ? throw new HttpRequestException("Connection refused") : Task.CompletedTask;
        using var s = new NetcupSetup(api);
        var (_, ruleId) = s.Bind("home");
        var now = DateTime.UtcNow;
        s.Updater.Clock = () => now;
        await s.RunAsync(); // Netcup does not answer: no TTL
        Assert.Null(s.Env.Config.Read(c => c.Domains.Single().Zones));
        Assert.Equal("Netcup: the API cannot be reached (Connection refused)", s.Rule(ruleId).LastError);

        down = false;
        now = now.AddMinutes(1);
        await s.RunAsync(); // written, the check waits
        Assert.Equal(0, s.Api.Count("infoDnsZone"));

        now = now.AddMinutes(5);
        await s.RunAsync();
        Assert.Equal(1, s.Api.Count("infoDnsZone"));
        Assert.Equal(7200, s.Env.Config.Read(c => c.Domains.Single().Zones!.Single().Ttl));
    }

    [Fact]
    public async Task A_cancelled_pass_is_not_a_failure()
    {
        var api = Api(("home", "A", "198.51.100.1"));
        var reached = new TaskCompletionSource();
        api.Before = async (action, ct) =>
        {
            if (action != "updateDnsRecords") return;
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        using var s = new NetcupSetup(api);
        var (_, ruleId) = s.Bind("home");
        using var cts = new CancellationTokenSource();

        var pass = s.Updater.RunNowAsync(cts.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);

        var rule = s.Rule(ruleId);
        Assert.Equal(0, rule.FailCount);
        Assert.Null(rule.LastError);
        Assert.False(rule.LastResult?.StartsWith("err", StringComparison.Ordinal) ?? false);
        Assert.Contains("logout", api.Actions); // the session is closed all the same
        Assert.False(s.Updater.Running);
    }

    [Fact]
    public async Task A_pass_asked_for_runs_in_the_background_and_never_twice_at_once()
    {
        var api = Api(("home", "A", "198.51.100.1"));
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        api.Before = async (action, _) =>
        {
            if (action != "login") return;
            reached.TrySetResult();
            await release.Task;
        };
        using var s = new NetcupSetup(api);
        var (_, ruleId) = s.Bind("home");

        var first = s.Updater.RequestRun();
        Assert.True(first.Started);
        Assert.True(first.Running);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(s.Updater.Running);

        Assert.False(s.Updater.RequestRun().Started);
        Assert.True(s.Updater.RequestRun().Running);
        release.SetResult();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((s.Updater.Running || s.Updater.LastPassAt == null || s.Rule(ruleId).LastResult == null) && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(200); // the pass that follows (nothing to write)
        while (s.Updater.Running && DateTime.UtcNow < deadline) await Task.Delay(20);

        Assert.StartsWith("ok: updated", s.Rule(ruleId).LastResult);
        Assert.Equal(1, api.MostOpen);        // never two sessions at once
        Assert.Equal(1, api.Count("login"));  // the pass that followed found nothing to write
    }

    [Fact]
    public void The_public_ip_is_kept_after_a_failed_lookup_and_dropped_after_three()
    {
        var entry = new SourceEntry { CurrentIp = "203.0.113.5", CurrentIpv6 = "2001:db8::5" };

        Assert.NotNull(UpdaterService.ApplyPublicIp(entry, null, null));
        Assert.Equal("203.0.113.5", entry.CurrentIp);
        Assert.Equal("2001:db8::5", entry.CurrentIpv6);
        Assert.Contains("keeping the last address", entry.LastError);

        UpdaterService.ApplyPublicIp(entry, null, null);
        Assert.Equal("203.0.113.5", entry.CurrentIp); // two in a row: still kept

        Assert.Equal("no IP", UpdaterService.ApplyPublicIp(entry, null, null)); // the third: dropped
        Assert.Null(entry.CurrentIp);
        Assert.Null(entry.CurrentIpv6);

        Assert.Null(UpdaterService.ApplyPublicIp(entry, "203.0.113.6", null));
        Assert.Equal("203.0.113.6", entry.CurrentIp);
        Assert.Equal(0, entry.MissesIpv4);
    }

    [Fact]
    public void A_success_between_two_failed_lookups_starts_counting_again()
    {
        var entry = new SourceEntry { CurrentIp = "203.0.113.5" };
        UpdaterService.ApplyPublicIp(entry, null, null);
        UpdaterService.ApplyPublicIp(entry, null, null);
        Assert.Null(UpdaterService.ApplyPublicIp(entry, "203.0.113.5", null));
        UpdaterService.ApplyPublicIp(entry, null, null);
        UpdaterService.ApplyPublicIp(entry, null, null);
        Assert.Equal("203.0.113.5", entry.CurrentIp);
    }

    [Fact]
    public async Task The_updater_keeps_the_public_ip_when_the_echo_services_fail()
    {
        using var env = new TestEnvironment();
        var updater = TestUpdater.Create(env, new StubHandler(_ => throw new HttpRequestException("no route")));
        env.Config.Mutate(c => c.Sources.Add(new SourceGroup
        {
            Name = "WAN", Kind = SourceKind.PublicIp,
            Entries = { new SourceEntry { Label = "Public IP", CurrentIp = "203.0.113.5" } } // never checked: due now
        }));

        await updater.RunNowAsync(CancellationToken.None);

        var entry = env.Config.Read(c => c.Sources.Single().Entries.Single());
        Assert.Equal("203.0.113.5", entry.CurrentIp);
        Assert.Equal(1, entry.MissesIpv4);
        Assert.NotNull(entry.LastError);
    }
}

/// <summary>The engine API of apiVersion 2 over a stand-in of Netcup: <c>/run</c> answers 202 at once, <c>lastError</c> and the zones' TTL.</summary>
public sealed class NetcupApiTests(MatddnsFactory site) : IClassFixture<MatddnsFactory>
{
    private (HttpClient Api, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> App) Start(FakeNetcup netcup)
    {
        var app = site.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton(new NetcupClient(new StubHttpClientFactory(netcup))))));
        app.Services.GetRequiredService<ConfigService>().Mutate(c => { c.Sources.Clear(); c.Domains.Clear(); c.Rules.Clear(); c.PendingDeletes.Clear(); });
        var api = app.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatddnsFactory.EngineKey);
        return (api, app);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    // A static source, a Netcup legacy group with home.example.org (A) and its rule, through the engine API.
    private static async Task<(string GroupId, string RuleId)> ProvisionAsync(HttpClient api, string customer = FakeNetcup.Customer)
    {
        var source = await Json(await api.PostAsJsonAsync("/api/v1/sources", new { name = "nc-static", kind = "Static", @static = new { ip = "203.0.113.5" } }));
        var group = await Json(await api.PostAsJsonAsync("/api/v1/domains", new
        {
            name = "nc-group", kind = "Netcup",
            netcup = new { customerNumber = customer, apiKey = FakeNetcup.Key, apiPassword = FakeNetcup.Password },
            entries = new[] { new { hostname = "home.example.org", type = "A", domain = "example.org" } },
        }));
        var rule = await Json(await api.PostAsJsonAsync("/api/v1/rules", new
        {
            domainGroupId = group.GetProperty("id").GetString(),
            domainEntryId = group.GetProperty("entries")[0].GetProperty("id").GetString(),
            sourceEntryIdsInOrder = new[] { source.GetProperty("entries")[0].GetProperty("id").GetString() },
        }));
        return (group.GetProperty("id").GetString()!, rule.GetProperty("id").GetString()!);
    }

    private static async Task<JsonElement> RuleAsync(HttpClient api, string id) =>
        (await Json(await api.GetAsync("/api/v1/rules"))).EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);

    private static async Task<JsonElement> WaitForRunAsync(HttpClient api, string ruleId)
    {
        for (var i = 0; i < 250; i++)
        {
            var rule = await RuleAsync(api, ruleId);
            if (rule.GetProperty("lastRun").ValueKind == JsonValueKind.String) return rule;
            await Task.Delay(40);
        }
        throw new TimeoutException("the pass did not run");
    }

    [Fact]
    public async Task Run_answers_202_at_once_and_does_not_start_a_second_pass()
    {
        var netcup = new FakeNetcup().Zone("example.org", 3600, ("home", "A", "198.51.100.1"));
        var release = new TaskCompletionSource();
        netcup.Before = async (action, _) => { if (action == "login") await release.Task; };
        var (api, app) = Start(netcup);
        using (app)
        {
            var (_, ruleId) = await ProvisionAsync(api);
            try
            {
                var first = await api.PostAsync("/api/v1/run", null); // answered while the pass waits at the login
                Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
                Assert.True((await Json(first)).GetProperty("running").GetBoolean());

                var second = await Json(await api.PostAsync("/api/v1/run", null));
                Assert.False(second.GetProperty("started").GetBoolean());
                Assert.True(second.GetProperty("running").GetBoolean());
                Assert.True((await Json(await api.GetAsync("/api/v1/status"))).GetProperty("running").GetBoolean());
            }
            finally { release.SetResult(); }

            var rule = await WaitForRunAsync(api, ruleId);
            Assert.StartsWith("ok:", rule.GetProperty("lastResult").GetString());
            Assert.Equal(JsonValueKind.Null, rule.GetProperty("lastError").ValueKind);
            Assert.Equal(1, netcup.MostOpen);

            // the zone's TTL, read in the same session
            var group = (await Json(await api.GetAsync("/api/v1/domains"))).EnumerateArray().Single(g => g.GetProperty("name").GetString() == "nc-group");
            Assert.Equal(3600, group.GetProperty("zoneTtl").GetInt32());
            var zone = group.GetProperty("zones").EnumerateArray().Single();
            Assert.Equal("example.org", zone.GetProperty("name").GetString());
            Assert.Equal(3600, zone.GetProperty("ttl").GetInt32());

            for (var i = 0; i < 100 && (await Json(await api.GetAsync("/api/v1/status"))).GetProperty("running").GetBoolean(); i++) await Task.Delay(40);
            Assert.Equal(JsonValueKind.String, (await Json(await api.GetAsync("/api/v1/status"))).GetProperty("lastPassAt").ValueKind);
        }
    }

    [Fact]
    public async Task Run_answers_requestedAt_and_status_says_when_the_last_finished_pass_started()
    {
        var netcup = new FakeNetcup().Zone("example.org", 3600, ("home", "A", "198.51.100.1"));
        var (api, app) = Start(netcup);
        using (app)
        {
            var (_, ruleId) = await ProvisionAsync(api);

            var run = await Json(await api.PostAsync("/api/v1/run", null));
            var requestedAt = run.GetProperty("requestedAt").GetDateTime();

            // the caller's way (README): wait until lastPassStartedAt is at or after requestedAt, then read the rules
            DateTime? startedAt = null;
            for (var i = 0; i < 250; i++)
            {
                var status = await Json(await api.GetAsync("/api/v1/status"));
                var started = status.GetProperty("lastPassStartedAt");
                if (started.ValueKind == JsonValueKind.String && started.GetDateTime() >= requestedAt) { startedAt = started.GetDateTime(); break; }
                await Task.Delay(40);
            }
            Assert.NotNull(startedAt);
            var rule = await RuleAsync(api, ruleId);
            Assert.StartsWith("ok: updated", rule.GetProperty("lastResult").GetString());
            Assert.True(rule.GetProperty("lastRun").GetDateTime() >= requestedAt);
        }
    }

    [Fact]
    public async Task A_failed_login_is_the_last_error_of_the_rule_and_a_zone_not_read_has_no_ttl()
    {
        var netcup = new FakeNetcup().Zone("example.org", 3600, ("home", "A", "198.51.100.1"));
        var (api, app) = Start(netcup);
        using (app)
        {
            var (_, ruleId) = await ProvisionAsync(api, customer: "99999");
            var group = (await Json(await api.GetAsync("/api/v1/domains"))).EnumerateArray().Single(g => g.GetProperty("name").GetString() == "nc-group");
            Assert.Equal(JsonValueKind.Null, group.GetProperty("zoneTtl").ValueKind);
            Assert.Equal(JsonValueKind.Null, group.GetProperty("zones")[0].GetProperty("ttl").ValueKind);
            Assert.Equal(JsonValueKind.Null, (await RuleAsync(api, ruleId)).GetProperty("lastError").ValueKind);

            Assert.Equal(HttpStatusCode.Accepted, (await api.PostAsync("/api/v1/run", null)).StatusCode);
            var rule = await WaitForRunAsync(api, ruleId);

            Assert.Equal("Netcup: login failed (wrong customer number, API key or API password)", rule.GetProperty("lastError").GetString());
            Assert.StartsWith("err:", rule.GetProperty("lastResult").GetString());
        }
    }
}
