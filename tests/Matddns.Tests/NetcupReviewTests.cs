using Matddns.Models;
using Matddns.Services;

namespace Matddns.Tests;

/// <summary>
/// The fixes after the review of the Netcup legacy work: the hour a record waits before it is deleted, the order and the retry of an update,
/// a success without records, round robin, the heir across the Netcup kinds, a rule whose target changed, and the passes asked for.
/// </summary>
public class NetcupReviewTests
{
    private static FakeNetcup Api(params (string Host, string Type, string Destination)[] records) =>
        new FakeNetcup().Zone("example.org", 300, records);

    private static DateTime Later(TimeSpan by) => DateTime.UtcNow + by;

    // A record Matddns created for home, whose entry and rule are then removed (as a caller does that sends the list without the app).
    private static async Task<string> CreatedThenGoneAsync(NetcupSetup s)
    {
        var (entryId, _) = s.Bind("home");
        await s.RunAsync();
        var created = s.Api.In("example.org").Single(r => r.Hostname == "home").Id;
        Assert.Equal(created, s.Entry(entryId)!.ProviderRecordId);
        s.Env.Config.Mutate(c =>
        {
            c.Domains.Single(g => g.Id == s.Group.Id).Entries.RemoveAll(e => e.Id == entryId);
            c.Rules.RemoveAll(r => r.DomainEntryId == entryId);
        });
        return created;
    }

    private static DomainGroup AddGroup(NetcupSetup s, DomainGroup group, string record = "home", DnsRecordType type = DnsRecordType.A)
    {
        group.Entries.Add(new DomainEntry { Hostname = $"{record}.example.org", Type = type, RecordName = record, Domain = "example.org" });
        s.Env.Config.Mutate(c => c.Domains.Add(group));
        return group;
    }

    // ---- 1. an hour before a record whose entry is gone is deleted

    [Fact]
    public async Task A_record_whose_entry_is_gone_is_deleted_only_after_an_hour()
    {
        using var s = new NetcupSetup(Api(("mail", "A", "192.0.2.25")), allowCreate: true);
        var created = await CreatedThenGoneAsync(s);
        var pending = s.Env.Config.Read(c => c.PendingDeletes.Single());
        Assert.Equal(pending.Since + OwnedRecords.Grace, pending.NextTry);

        s.Api.Actions.Clear();
        await s.RunAsync();
        s.Updater.Clock = () => Later(TimeSpan.FromMinutes(59));
        await s.RunAsync();
        Assert.Equal(0, s.Api.Count("updateDnsRecords"));
        Assert.Contains(s.Api.In("example.org"), r => r.Id == created);

        s.Updater.Clock = () => Later(TimeSpan.FromMinutes(61));
        await s.RunAsync();
        Assert.DoesNotContain(s.Api.In("example.org"), r => r.Id == created);
        Assert.Contains(s.Api.In("example.org"), r => r.Hostname == "mail");
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
    }

    [Fact]
    public async Task An_entry_that_comes_back_within_the_hour_takes_its_record_back()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        var created = await CreatedThenGoneAsync(s);
        await s.RunAsync(); // a pass while it is away: nothing is deleted

        var (entryId, ruleId) = s.Bind("home"); // the app is back (a new entry, the same record)
        await s.RunAsync();

        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
        var entry = s.Entry(entryId)!;
        Assert.Equal(created, entry.ProviderRecordId);
        Assert.True(entry.CreatedByMatddns);
        Assert.Equal(created, s.Api.In("example.org").Single().Id); // no second record
        Assert.StartsWith("ok: unchanged", s.Rule(ruleId).LastResult);

        s.Updater.Clock = () => Later(TimeSpan.FromHours(2));
        await s.RunAsync();
        Assert.Equal(created, s.Api.In("example.org").Single().Id);
    }

    // ---- 2. the deletes first; a refused update sent again change by change

    [Fact]
    public async Task The_deletes_go_first_so_a_CNAME_can_take_the_place_of_an_A_record()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        var (entryId, ruleId) = s.Bind("home");
        await s.RunAsync();
        var oldId = s.Api.In("example.org").Single().Id;

        // the same entry now wants a CNAME: the old A record goes in this pass, not after an hour
        s.Env.Config.Mutate(c =>
        {
            c.Domains.Single().Entries.Single(e => e.Id == entryId).Type = DnsRecordType.CNAME;
            c.Rules.Single(r => r.Id == ruleId).CnameTargets = ["target.example.net"];
        });
        await s.RunAsync();

        var sent = s.Api.Updates.Last()["dnsrecordset"]!["dnsrecords"]!.AsArray();
        Assert.Equal(2, sent.Count);
        Assert.True(sent[0]!["deleterecord"]!.GetValue<bool>());
        Assert.Equal(oldId, (string?)sent[0]!["id"]);
        Assert.Equal("CNAME", (string?)sent[1]!["type"]);
        var record = s.Api.In("example.org").Single();
        Assert.Equal("CNAME", record.Type);
        Assert.Equal("target.example.net", record.Destination);
        Assert.Equal(record.Id, s.Entry(entryId)!.ProviderRecordId);
        Assert.StartsWith("ok: created", s.Rule(ruleId).LastResult);
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
    }

    [Fact]
    public async Task A_record_that_a_new_CNAME_of_its_name_displaces_does_not_wait_the_hour()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        var created = await CreatedThenGoneAsync(s);
        var (entryId, ruleId) = s.Bind("home", type: DnsRecordType.CNAME); // removed and sent again as another type: no coming back for the A record
        s.Env.Config.Mutate(c => c.Rules.Single(r => r.Id == ruleId).CnameTargets = ["target.example.net"]);

        await s.RunAsync();

        var record = s.Api.In("example.org").Single();
        Assert.NotEqual(created, record.Id);
        Assert.Equal("CNAME", record.Type);
        Assert.Equal(record.Id, s.Entry(entryId)!.ProviderRecordId);
        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
    }

    [Fact]
    public async Task A_refused_update_is_sent_again_change_by_change()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1"), ("bad", "A", "198.51.100.1"), ("www", "A", "198.51.100.1")));
        var home = s.Bind("home");
        var bad = s.Bind("bad");
        var www = s.Bind("www");
        s.Api.Refuse = r => (string?)r["hostname"] == "bad";

        await s.RunAsync();

        Assert.Equal(1, s.Api.Count("login")); // the same session
        Assert.Equal(4, s.Api.Count("updateDnsRecords")); // all three together, then each on its own
        Assert.All(s.Api.Updates.Skip(1), u => Assert.Single(u["dnsrecordset"]!["dnsrecords"]!.AsArray()));
        var records = s.Api.In("example.org");
        Assert.Equal(NetcupSetup.Ipv4, records.Single(r => r.Hostname == "home").Destination);
        Assert.Equal(NetcupSetup.Ipv4, records.Single(r => r.Hostname == "www").Destination);
        Assert.Equal("198.51.100.1", records.Single(r => r.Hostname == "bad").Destination);
        Assert.StartsWith("ok: updated", s.Rule(home.RuleId).LastResult);
        Assert.StartsWith("ok: updated", s.Rule(www.RuleId).LastResult);
        Assert.Null(s.Rule(www.RuleId).LastError);
        Assert.StartsWith("Netcup: the change was refused (The record bad is not valid.)", s.Rule(bad.RuleId).LastError);
    }

    // ---- 3. a success without a list of records

    [Fact]
    public async Task A_success_without_a_list_of_records_is_not_read_as_an_empty_zone()
    {
        var api = Api(("home", "A", "198.51.100.1"));
        api.NoRecordList = true;
        using var s = new NetcupSetup(api, allowCreate: true);
        var (entryId, ruleId) = s.Bind("home");

        await s.RunAsync();

        Assert.Equal(0, s.Api.Count("updateDnsRecords")); // no duplicate created
        Assert.Single(s.Api.In("example.org"));
        Assert.Null(s.Entry(entryId)!.ProviderRecordId); // the owner's record is never taken for one Matddns created
        Assert.Equal("Netcup: the records of example.org cannot be read (the answer has no list of records)", s.Rule(ruleId).LastError);
    }

    [Fact]
    public async Task An_empty_zone_that_Netcup_answers_with_no_records_is_filled_and_the_record_is_Matddns_own()
    {
        using var s = new NetcupSetup(new FakeNetcup().Zone("example.org"), allowCreate: true);
        var (entryId, ruleId) = s.Bind("home");

        await s.RunAsync();

        var record = s.Api.In("example.org").Single();
        Assert.Equal(record.Id, s.Entry(entryId)!.ProviderRecordId);
        Assert.True(s.Entry(entryId)!.CreatedByMatddns);
        Assert.Null(s.Rule(ruleId).LastError);
    }

    // ---- 4. round robin

    [Fact]
    public async Task A_round_robin_set_is_left_alone_and_the_rule_says_why()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1"), ("home", "A", "198.51.100.2")));
        var (_, ruleId) = s.Bind("home");

        await s.RunAsync();

        Assert.Equal(0, s.Api.Count("updateDnsRecords"));
        Assert.Equal(["198.51.100.1", "198.51.100.2"], s.Api.In("example.org").Select(r => r.Destination));
        Assert.Equal("Netcup: several A records for home with different values; Matddns leaves them", s.Rule(ruleId).LastError);
        Assert.StartsWith("err:", s.Rule(ruleId).LastResult);
    }

    // ---- 5. the heir across the Netcup kinds; a rule whose target changed

    [Fact]
    public async Task A_group_of_the_same_customer_with_another_api_key_takes_the_record_back()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        var created = await CreatedThenGoneAsync(s);
        var other = AddGroup(s, new DomainGroup
        {
            Name = "Netcup, new key", Kind = DomainKind.Netcup,
            Netcup = new NetcupSettings { CustomerNumber = " " + FakeNetcup.Customer, ApiKey = "another-key", ApiPassword = "another-password" },
        });

        await s.RunAsync();

        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
        var heir = s.Env.Config.Read(c => c.Domains.Single(g => g.Id == other.Id).Entries.Single());
        Assert.Equal(created, heir.ProviderRecordId);
        Assert.True(heir.CreatedByMatddns);
        s.Updater.Clock = () => Later(TimeSpan.FromHours(2));
        await s.RunAsync();
        Assert.Contains(s.Api.In("example.org"), r => r.Id == created);
    }

    [Fact]
    public async Task A_group_of_the_CloudDNS_API_with_the_record_keeps_it()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        var created = await CreatedThenGoneAsync(s);
        AddGroup(s, new DomainGroup { Name = "Netcup", Kind = DomainKind.NetcupCloud, NetcupCloud = new NetcupCloudSettings { ApiKey = "cloud-key" } });

        await s.RunAsync();

        Assert.Empty(s.Env.Config.Read(c => c.PendingDeletes));
        s.Updater.Clock = () => Later(TimeSpan.FromHours(2));
        await s.RunAsync();
        Assert.Contains(s.Api.In("example.org"), r => r.Id == created);
        Assert.Equal(1, s.Api.Count("updateDnsRecords")); // only the create of the first pass
    }

    [Fact]
    public async Task A_group_of_another_customer_is_no_heir()
    {
        using var s = new NetcupSetup(Api(), allowCreate: true);
        var created = await CreatedThenGoneAsync(s);
        AddGroup(s, new DomainGroup
        {
            Name = "Someone else", Kind = DomainKind.Netcup,
            Netcup = new NetcupSettings { CustomerNumber = "99999", ApiKey = FakeNetcup.Key, ApiPassword = FakeNetcup.Password },
        });

        await s.RunAsync();
        Assert.Single(s.Env.Config.Read(c => c.PendingDeletes));

        s.Updater.Clock = () => Later(TimeSpan.FromMinutes(61));
        await s.RunAsync();
        Assert.DoesNotContain(s.Api.In("example.org"), r => r.Id == created);
    }

    [Fact]
    public async Task A_rule_writes_again_when_its_record_changed()
    {
        using var s = new NetcupSetup(Api(("home", "A", "198.51.100.1"), ("www", "A", "198.51.100.1"), ("home2", "A", "198.51.100.1")));
        var (_, ruleId) = s.Bind("home");
        await s.RunAsync();
        Assert.StartsWith("ok: updated home", s.Rule(ruleId).LastResult);

        // the rule now points at another record of the group
        var www = new DomainEntry { Hostname = "www.example.org", Type = DnsRecordType.A, RecordName = "www", Domain = "example.org" };
        s.Env.Config.Mutate(c =>
        {
            c.Domains.Single().Entries.Add(www);
            c.Rules.Single(r => r.Id == ruleId).DomainEntryId = www.Id;
        });
        Assert.Null(s.Rule(ruleId).LastResult); // reset: it writes again
        await s.RunAsync();
        Assert.StartsWith("ok: updated www", s.Rule(ruleId).LastResult);
        Assert.Equal(NetcupSetup.Ipv4, s.Api.In("example.org").Single(r => r.Hostname == "www").Destination);

        // the record itself is renamed
        s.Env.Config.Mutate(c =>
        {
            var e = c.Domains.Single().Entries.Single(x => x.Id == www.Id);
            e.RecordName = "home2";
            e.Hostname = "home2.example.org";
        });
        await s.RunAsync();
        Assert.StartsWith("ok: updated home2", s.Rule(ruleId).LastResult);
        Assert.Equal(NetcupSetup.Ipv4, s.Api.In("example.org").Single(r => r.Hostname == "home2").Destination);

        // a save that changes nothing of the target keeps the result
        var before = s.Rule(ruleId).LastResult;
        s.Env.Config.Mutate(c => c.Rules.Single(r => r.Id == ruleId).IntervalSeconds = 600);
        Assert.Equal(before, s.Rule(ruleId).LastResult);
    }

    // ---- 6. and 7. the passes asked for

    private static async Task Until(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(what);
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_pass_that_starts_at_or_after_requestedAt_follows_every_request()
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
        s.Bind("home");
        Assert.Null(s.Updater.LastPassStartedAt);

        var first = s.Updater.RequestRun();
        Assert.True(first.Started);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = s.Updater.RequestRun(); // during the pass: it started before this request
        Assert.False(second.Started);
        Assert.True(second.RequestedAt >= first.RequestedAt);
        release.SetResult();

        await Until(() => s.Updater.PassesFinished >= 1, "the first pass");
        Assert.True(s.Updater.LastPassStartedAt >= first.RequestedAt);
        await Until(() => s.Updater.LastPassStartedAt >= second.RequestedAt, "a pass after the second request");
        Assert.Equal(2, s.Updater.PassesFinished);
        Assert.True(s.Updater.LastPassAt >= s.Updater.LastPassStartedAt);
    }

    [Fact]
    public async Task Requests_during_a_pass_queue_one_more_pass_at_most_whatever_the_rules()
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
        s.Bind("home");
        var (_, disabled) = s.Bind("www");
        s.Env.Config.Mutate(c =>
        {
            c.Rules.Single(r => r.Id == disabled).Enabled = false;
            c.Rules.Add(new Rule { DomainGroupId = s.Group.Id, DomainEntryId = "gone", SourceEntryIdsInOrder = { s.Source.Entries[0].Id } }); // target missing
        });

        s.Updater.RequestRun();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 10; i++) Assert.False(s.Updater.RequestRun().Started);
        release.SetResult();

        await Until(() => s.Updater.PassesFinished >= 2 && !s.Updater.Running, "the pass that follows");
        await Task.Delay(300);
        Assert.Equal(2, s.Updater.PassesFinished); // the one that ran and one more, never ten

        // each request after that is one pass, also with a rule that never runs and one without its record
        var request = s.Updater.RequestRun();
        Assert.True(request.Started);
        await Until(() => s.Updater.LastPassStartedAt >= request.RequestedAt && !s.Updater.Running, "the pass of the request");
        await Task.Delay(300);
        Assert.Equal(3, s.Updater.PassesFinished);
        Assert.Equal("target missing", s.Env.Config.Read(c => c.Rules.Single(r => r.DomainEntryId == "gone").LastResult));
    }
}
