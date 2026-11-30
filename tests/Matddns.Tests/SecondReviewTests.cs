using System.Net;
using System.Text;
using Matddns.Models;
using Matddns.Services;

namespace Matddns.Tests;

/// <summary>The findings of the second review (November 2026), each with the scenario that showed it.</summary>
public class SecondReviewUpdaterTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task A_write_cancelled_by_a_stop_is_neither_a_failure_nor_saved()
    {
        using var stop = new CancellationTokenSource();
        var dyndns = new StubHandler(_ =>
        {
            stop.Cancel(); // Matddns stops while the provider is being asked
            throw new TaskCanceledException();
        });
        var (_, ruleId) = TestUpdater.StaticToDynDns(_env, "203.0.113.7");
        var updater = TestUpdater.Create(_env, dyndns);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updater.RunNowAsync(stop.Token));

        var rule = _env.Config.Current.Rules.Single(r => r.Id == ruleId);
        Assert.Equal(0, rule.FailCount);
        Assert.Null(rule.LastResult);
        Assert.DoesNotContain(_env.Log.Recent(20), e => e.Level == Services.LogLevel.Error);
    }

    [Fact]
    public async Task A_rule_that_points_at_another_record_writes_it_although_the_value_is_the_same()
    {
        var dyndns = StubHandler.Text("good 203.0.113.7");
        var (_, ruleId) = TestUpdater.StaticToDynDns(_env, "203.0.113.7");
        var updater = TestUpdater.Create(_env, dyndns);
        await updater.RunNowAsync(default);
        Assert.Single(dyndns.Calls);

        // a second record in the group, and the rule moved onto it (as the rule page or Mattiverse does)
        var app = new DomainEntry { Hostname = "app.example.com", Type = DnsRecordType.A };
        _env.Config.Mutate(c =>
        {
            c.Domains[0].Entries.Add(app);
            c.Rules.Single(r => r.Id == ruleId).DomainEntryId = app.Id;
        });
        Assert.NotEqual(_env.Config.Current.Rules[0].LastTarget, UpdaterService.TargetOf(_env.Config.Current.Rules[0], _env.Config.Current));

        await updater.RunNowAsync(default);

        Assert.Equal(2, dyndns.Calls.Count);
        Assert.Contains("h=app.example.com", dyndns.Calls[1].Uri.Query);
        Assert.Equal(UpdaterService.TargetOf(_env.Config.Current.Rules[0], _env.Config.Current), _env.Config.Current.Rules[0].LastTarget);

        // the same again is no write
        await updater.RunNowAsync(default);
        Assert.Equal(2, dyndns.Calls.Count);
    }

    [Fact]
    public async Task A_rule_from_before_takes_its_target_without_writing_again()
    {
        var dyndns = StubHandler.Text("good 203.0.113.7");
        var (sourceId, ruleId) = TestUpdater.StaticToDynDns(_env, "203.0.113.7");
        var entryId = _env.Config.Current.Sources.Single(s => s.Id == sourceId).Entries[0].Id;
        _env.Config.Mutate(c =>
        {
            var r = c.Rules.Single(x => x.Id == ruleId);
            (r.LastValue, r.LastUsedSourceId, r.LastResult, r.LastTarget) = ("203.0.113.7", entryId, "ok: good", null);
        });

        await TestUpdater.Create(_env, dyndns).RunNowAsync(default);

        Assert.Empty(dyndns.Calls);
        Assert.NotNull(_env.Config.Current.Rules.Single().LastTarget);
    }

    [Fact]
    public void Another_update_URL_is_another_target()
    {
        TestUpdater.StaticToDynDns(_env, "203.0.113.7");
        var before = UpdaterService.TargetOf(_env.Config.Current.Rules[0], _env.Config.Current);

        _env.Config.Mutate(c => c.Domains[0].DynDns!.UpdateUrl = "https://other.example.net/nic/update?hostname={hostname}&myip={ipv4}");

        Assert.NotEqual(before, UpdaterService.TargetOf(_env.Config.Current.Rules[0], _env.Config.Current));
    }

    [Fact]
    public void A_rule_without_an_interval_tries_a_failed_write_again_after_the_wait()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var rule = new Rule { OnChange = true, IntervalSeconds = 0, LastRun = now.AddSeconds(-31), LastResult = "err: timeout", FailCount = 1, LastSourceSignature = "sig" };

        Assert.True(UpdaterService.RuleDue(rule, now, "sig"));
        rule.LastRun = now.AddSeconds(-10);
        Assert.False(UpdaterService.RuleDue(rule, now, "sig"));
    }

    [Fact]
    public void A_source_without_entries_waits_its_interval_too()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var empty = new SourceGroup { Kind = SourceKind.Unifi };

        Assert.True(UpdaterService.SourceDue(empty, now, 60, DateTime.MinValue));
        Assert.False(UpdaterService.SourceDue(empty, now, 60, now.AddSeconds(-20)));
        Assert.True(UpdaterService.SourceDue(empty, now, 60, now.AddSeconds(-60)));

        var polled = new SourceGroup { Entries = { new SourceEntry { LastChecked = now.AddSeconds(-20) } } };
        Assert.False(UpdaterService.SourceDue(polled, now, 60, DateTime.MinValue));
        polled.Entries.Add(new SourceEntry());
        Assert.True(UpdaterService.SourceDue(polled, now, 60, DateTime.MinValue)); // a new entry is asked at once
    }
}

public class SecondReviewDataTests
{
    [Fact]
    public void Dropping_a_source_takes_its_CNAME_target_along()
    {
        var config = new AppConfig { Rules = { new Rule { SourceEntryIdsInOrder = { "s1", "s2", "s3" }, CnameTargets = { "a.example.net", "b.example.net", "c.example.net" } } } };

        config.DropSourceEntries(["s2"]);

        Assert.Equal(["s1", "s3"], config.Rules[0].SourceEntryIdsInOrder);
        Assert.Equal(["a.example.net", "c.example.net"], config.Rules[0].CnameTargets); // s3 keeps c, it does not get b
    }

    [Theory]
    [InlineData("*", "example.com", "*.example.com")]
    [InlineData("@", "example.com", "example.com")]
    [InlineData("", "example.com", "example.com")]
    [InlineData("home", "example.com", "home.example.com")]
    [InlineData("*.lab", "example.com", "*.lab.example.com")]
    public void A_record_name_in_a_zone_is_its_full_name(string record, string zone, string fqdn)
    {
        Assert.Equal(fqdn, InputCheck.RecordFqdn(record, zone));
        Assert.True(InputCheck.IsRecordName(fqdn));
    }

    [Theory]
    [InlineData("a.*.example.com")]
    [InlineData("*")]
    [InlineData("**.example.com")]
    public void A_wildcard_is_only_the_first_label(string name)
        => Assert.False(InputCheck.IsRecordName(name));

    [Fact]
    public void The_migration_gives_a_stored_wildcard_record_its_real_name()
    {
        using var env = new TestEnvironment("""
            { "schemaVersion": 2, "domains": [ { "id": "cf", "kind": "Cloudflare", "entries": [
                { "id": "w", "hostname": "example.com", "type": "A", "domain": "example.com", "recordName": "*" },
                { "id": "apex", "hostname": "example.com", "type": "AAAA", "domain": "example.com", "recordName": "@" } ] } ] }
            """);

        var entries = env.Config.Current.Domains.Single().Entries;
        Assert.Equal("*.example.com", entries.Single(e => e.Id == "w").Hostname);
        Assert.Equal("example.com", entries.Single(e => e.Id == "apex").Hostname);
    }

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5")]
    [InlineData(" 203.0.113.5 ", "203.0.113.5")]
    [InlineData("::ffff:203.0.113.5", "203.0.113.5")]
    [InlineData("2001:DB8:0::1", "2001:db8::1")]
    [InlineData("1.2.3", null)]
    [InlineData("0x7f.0.0.1", null)]
    [InlineData("010.1.1.1", null)]
    [InlineData("fe80::1%2", null)]
    [InlineData("garbage", null)]
    public void An_address_is_taken_only_as_it_is_written(string input, string? written)
        => Assert.Equal(written, PushReceiver.Canonical(input)?.ToString());

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5")]
    [InlineData("2001:db8:1:2:aaaa::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:bbbb::9", "2001:db8:1:2::/64")]
    [InlineData("::ffff:198.51.100.4", "198.51.100.4")]
    public void Rate_limits_count_an_IPv6_network_as_one_caller(string address, string key)
        => Assert.Equal(key, ClientAddress.KeyOf(IPAddress.Parse(address)));

    [Fact]
    public void A_header_text_outside_ASCII_is_an_encoded_word()
    {
        Assert.Equal("Matddns: home.example.com (A) is now 203.0.113.7", NotificationService.HeaderText("Matddns: home.example.com (A) is now 203.0.113.7"));

        var encoded = NotificationService.HeaderText("Matddns: Source Home · WAN1 fails");
        Assert.StartsWith("=?UTF-8?B?", encoded);
        Assert.All(encoded, c => Assert.InRange(c, ' ', '~'));
        Assert.Equal("Matddns: Source Home · WAN1 fails", Encoding.UTF8.GetString(Convert.FromBase64String(encoded[10..^2])));

        // HttpClient sends it (a header with "·" itself would throw on the way out)
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://ntfy.example.net/topic");
        Assert.True(request.Headers.TryAddWithoutValidation("Title", encoded));
    }
}

public class SecondReviewPushTests : IDisposable
{
    private const string Token = "0123456789abcdef";
    private readonly TestEnvironment _env = new();
    private readonly SourceGroup _source = new() { Name = "Router", Kind = SourceKind.Push, Push = new PushSettings { Token = Token } };

    public SecondReviewPushTests() => _env.Config.Mutate(c => c.Sources.Add(_source));

    public void Dispose() => _env.Dispose();

    private PushReceiver Receiver(StubHandler api) => new(_env.Config, _env.Log, TestUpdater.Writer(new StubHttpClientFactory(api)), _env.History);

    [Fact]
    public async Task Without_an_address_the_callers_counts_only_when_it_is_public()
    {
        var receiver = Receiver(StubHandler.Text(""));

        Assert.Equal("no-ip", (await receiver.UpdateAsync(Token, null, null, null, null, "172.18.0.5", default)).Status); // a proxy in front
        var ok = await receiver.UpdateAsync(Token, null, null, null, null, "203.0.113.9", default);
        Assert.Equal("ok", ok.Status);
        Assert.Equal("203.0.113.9", ok.Ipv4);
    }

    [Fact]
    public async Task A_pushed_address_is_stored_as_it_is_written()
    {
        var receiver = Receiver(StubHandler.Text(""));

        await receiver.UpdateAsync(Token, null, null, "2001:DB8:0:0::5", null, null, default);
        Assert.Equal("no-ip", (await receiver.UpdateAsync(Token, null, "1.2.3", null, null, null, default)).Status);

        Assert.Equal("2001:db8::5", _env.Config.Current.Sources.Single().Entries.Single().CurrentIpv6);
    }

    [Fact]
    public async Task A_dynamic_host_that_could_not_be_written_gets_no_entry_and_the_entries_are_capped()
    {
        var zone = new DomainGroup { Name = "Netcup", Kind = DomainKind.Netcup, Netcup = new NetcupSettings { AllowDynamic = false } };
        _env.Config.Mutate(c =>
        {
            c.Domains.Add(zone);
            c.Rules.Add(new Rule { Dynamic = true, DynamicSourceId = _source.Id, DomainGroupId = zone.Id, DynamicZone = "example.com", DynamicPrefix = "dyn" });
        });

        // creating is off: the random name is refused by the provider and leaves nothing behind
        var refused = await Receiver(NetcupStub.EmptyZone()).UpdateAsync(Token, "random-4711.dyn.example.com", "203.0.113.5", null, null, null, default);
        Assert.Equal("error", refused.Status);
        Assert.Empty(_env.Config.Current.Sources.Single().Entries);

        // a full receiver drops the host that reported least recently
        var now = DateTime.UtcNow;
        _env.Config.Mutate(c =>
        {
            c.Domains[0].Netcup!.AllowDynamic = true;
            var g = c.Sources.Single();
            for (var i = 0; i < PushReceiver.MaxDynamicEntries; i++)
                g.Entries.Add(new SourceEntry { Id = $"h{i}", Label = $"h{i}.dyn.example.com", LastChecked = now.AddMinutes(-i) });
        });
        var written = await Receiver(NetcupStub.EmptyZone()).UpdateAsync(Token, "new.dyn.example.com", "203.0.113.5", null, null, null, default);
        Assert.Equal("ok", written.Status);
        var entries = _env.Config.Current.Sources.Single().Entries;
        Assert.Equal(PushReceiver.MaxDynamicEntries, entries.Count);
        Assert.Contains(entries, e => e.Label == "new.dyn.example.com");
        Assert.DoesNotContain(entries, e => e.Id == $"h{PushReceiver.MaxDynamicEntries - 1}"); // the oldest
    }
}

/// <summary>Changing your own password keeps the session as it was started (its start time, the sid and ID token of MatIdentity).</summary>
public sealed class OwnPasswordTests(MatddnsFactory site) : IClassFixture<MatddnsFactory>
{
    [Fact]
    public async Task An_account_that_MatIdentity_once_signed_out_stays_signed_in_after_changing_its_password()
    {
        site.AddUser("pw-owner", "owner-password-1");
        // MatIdentity signed this person out everywhere yesterday: sessions that started before are over, a new one is fine
        site.Configure(c => c.Users.Single(u => u.Username == "pw-owner").SignedOutAt = DateTimeOffset.UtcNow.AddDays(-1));
        var browser = site.Browser();
        var form = await browser.GetStringAsync("/Login?local=1");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Login?local=1", form, "pw-owner", "owner-password-1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Sources")).StatusCode);

        var page = await browser.GetStringAsync("/Users/Edit?name=pw-owner");
        var saved = await browser.PostAsync("/Users/Edit?handler=Save", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page),
            ["Name"] = "pw-owner",
            ["NewPassword"] = "owner-password-2",
        }));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Sources")).StatusCode);
    }
}
