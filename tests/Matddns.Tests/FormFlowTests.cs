using System.Net;
using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Matddns.Tests;

/// <summary>The forms of the pages as a browser sends them: every handler answers with a redirect to a page that exists (a 500 hides behind a created record otherwise).</summary>
[Collection("app")]
public class FormFlowTests
{
    private readonly AppFactory _app;

    public FormFlowTests(AppFactory app) => _app = app;

    private sealed class Flow
    {
        private readonly HttpClient _client;
        public Flow(HttpClient client) => _client = client;

        /// <summary>Posts a form, expects a redirect and that the page it points to renders; returns where it points.</summary>
        public async Task<string> Post(string handlerUrl, string formPage, params (string Key, string Value)[] fields)
        {
            var response = await AppFactory.PostForm(_client, handlerUrl, formPage, fields);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"POST {handlerUrl} answered {(int)response.StatusCode}");
            var location = response.Headers.Location!.ToString();
            var page = await _client.GetAsync(location);
            Assert.True(page.StatusCode == HttpStatusCode.OK, $"POST {handlerUrl} redirects to {location}, which answers {(int)page.StatusCode}");
            return location;
        }

        public static string IdOf(string location) => location[(location.IndexOf('=') + 1)..];
    }

    private ConfigService Config => _app.Services.GetRequiredService<ConfigService>();

    // Posts a form the server refuses: the page itself is the answer. Returns its HTML.
    private async Task<string> Refused(string handlerUrl, string formPage, params (string Key, string Value)[] fields)
    {
        var response = await AppFactory.PostForm(await _app.AdminAsync(), handlerUrl, formPage, fields);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST {handlerUrl} answered {(int)response.StatusCode}");
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    // The control with this id carries the mark of a refused field, and its message is below it.
    private static void AssertRefusedField(string html, string id, string message)
    {
        Assert.Matches($"<(input|select)[^>]*id=\"{id}\"[^>]*aria-invalid=\"true\"", html);
        Assert.Contains($"<span class=\"mat-error\" aria-live=\"polite\">{message}</span>", html);
        Assert.Contains($"href=\"#{id}\"", html); // the summary leads to it
    }

    [Fact]
    public async Task Source_forms_redirect_to_pages_that_exist()
    {
        var flow = new Flow(await _app.AdminAsync());

        var created = await flow.Post("/Sources/Edit?handler=Create", "/Sources/Edit", ("Name", "Flow source"), ("Kind", "Static"), ("IntervalSeconds", "60"), ("StaticIp", "203.0.113.50"));
        var id = Flow.IdOf(created);
        Assert.StartsWith("/Sources/Edit?id=", created);

        var form = $"/Sources/Edit?id={id}";
        Assert.StartsWith("/Sources/Edit", await flow.Post("/Sources/Edit?handler=Save", form, ("Id", id), ("Name", "Flow source renamed"), ("IntervalSeconds", "60"), ("StaticIp", "203.0.113.51")));
        Assert.StartsWith("/Sources/Edit", await flow.Post("/Sources/Edit?handler=Refresh", form, ("Id", id)));
        Assert.Equal("/Sources", await flow.Post("/Sources/Edit?handler=Delete", form, ("Id", id)));
    }

    [Fact]
    public async Task A_refused_source_keeps_what_was_typed_and_marks_the_field()
    {
        var html = await Refused("/Sources/Edit?handler=Create", "/Sources/Edit", ("Name", ""), ("Kind", "Unifi"), ("IntervalSeconds", "90"),
            ("UniUrl", "https://192.0.2.7"), ("UniSite", "branch"), ("UniUser", "reader"), ("UniPass", "typed-secret"));

        AssertRefusedField(html, "Name", "Please enter a name.");
        Assert.Contains("value=\"https://192.0.2.7\"", html);
        Assert.Contains("value=\"branch\"", html);
        Assert.Contains("value=\"reader\"", html);
        Assert.Contains("value=\"90\"", html);
        Assert.Matches("<option value=\"Unifi\" selected", html);
        Assert.DoesNotContain("typed-secret", html);
        Assert.DoesNotContain(Config.Current.Sources, s => s.Unifi?.Site == "branch");
    }

    [Theory]
    [InlineData("1.2.3", "", "StaticIp", "1.2.3 is not an IPv4 address. Example: 203.0.113.10.")]
    [InlineData("2001:db8::1", "", "StaticIp", "2001:db8::1 is not an IPv4 address. Example: 203.0.113.10.")]
    [InlineData("", "203.0.113.10", "StaticIpv6", "203.0.113.10 is not an IPv6 address. Example: 2001:db8::1.")]
    [InlineData("", "", "StaticIp", "Please enter an IPv4 or an IPv6 address.")]
    public async Task A_static_source_takes_only_whole_addresses(string ipv4, string ipv6, string field, string message)
    {
        var html = await Refused("/Sources/Edit?handler=Create", "/Sources/Edit", ("Name", "Refused static"), ("Kind", "Static"), ("StaticIp", ipv4), ("StaticIpv6", ipv6));

        AssertRefusedField(html, field, message);
        Assert.Contains("value=\"Refused static\"", html);
        Assert.DoesNotContain(Config.Current.Sources, s => s.Name == "Refused static");
    }

    [Fact]
    public async Task A_test_of_the_connection_saves_nothing_and_keeps_the_form()
    {
        var source = new SourceGroup { Name = "Test me", Kind = SourceKind.Matddns, Matddns = new MatddnsLinkSettings { BaseUrl = "https://old.example.com", Token = "stored-token" } };
        Config.Mutate(c => c.Sources.Add(source));

        // port 9 of this machine: nothing answers there
        var html = await Refused("/Sources/Edit?handler=Test", $"/Sources/Edit?id={source.Id}", ("Id", source.Id), ("Name", "Renamed"), ("MdUrl", "http://127.0.0.1:9"), ("MdToken", "typed-token"));

        Assert.Matches("mat-alert--danger\"[^>]*data-attention", html); // the reason itself comes in the language of the system
        Assert.Contains("Enter the token again before you save.", html);
        Assert.Contains("value=\"http://127.0.0.1:9\"", html);
        Assert.Contains("value=\"Renamed\"", html);
        Assert.DoesNotContain("typed-token", html);
        Assert.DoesNotContain("stored-token", html);
        var saved = Config.Current.Sources.Single(s => s.Id == source.Id);
        Assert.Equal(("Test me", "https://old.example.com", "stored-token"), (saved.Name, saved.Matddns!.BaseUrl, saved.Matddns.Token));
    }

    [Fact]
    public async Task An_empty_secret_keeps_the_stored_one()
    {
        var source = new SourceGroup { Name = "Keeps", Kind = SourceKind.Matddns, Matddns = new MatddnsLinkSettings { BaseUrl = "https://old.example.com", Token = "stored-token" } };
        var group = new DomainGroup { Name = "Keeps", Kind = DomainKind.Cloudflare, Cloudflare = new CloudflareSettings { ApiToken = "stored-token" } };
        Config.Mutate(c => { c.Sources.Add(source); c.Domains.Add(group); });
        var flow = new Flow(await _app.AdminAsync());

        await flow.Post("/Sources/Edit?handler=Save", $"/Sources/Edit?id={source.Id}", ("Id", source.Id), ("Name", "Keeps"), ("IntervalSeconds", "60"), ("MdUrl", "https://new.example.com"), ("MdToken", ""));
        await flow.Post("/Domains/Edit?handler=Save", $"/Domains/Edit?id={group.Id}", ("Id", group.Id), ("Name", "Keeps"), ("CfToken", ""), ("CfAllowDynamic", "true"));

        var saved = Config.Current.Sources.Single(s => s.Id == source.Id).Matddns!;
        Assert.Equal(("https://new.example.com", "stored-token"), (saved.BaseUrl, saved.Token));
        var cloudflare = Config.Current.Domains.Single(d => d.Id == group.Id).Cloudflare!;
        Assert.Equal(("stored-token", true), (cloudflare.ApiToken, cloudflare.AllowDynamic));
    }

    [Fact]
    public async Task A_gateway_is_renamed_and_deleted_on_its_own_page()
    {
        var cloud = new SourceGroup { Name = "Cloud", Kind = SourceKind.UnifiCloud, UnifiCloud = new UnifiCloudSettings { ApiKey = "k" } };
        cloud.Entries.Add(new SourceEntry { InterfaceName = "host-1", Label = "Branch", CurrentIp = "203.0.113.80" });
        Config.Mutate(c => c.Sources.Add(cloud));
        var flow = new Flow(await _app.AdminAsync());
        var page = $"/Sources/Gateway?source={cloud.Id}&entry={cloud.Entries[0].Id}";
        var source = $"/Sources/Edit?id={cloud.Id}";

        AssertRefusedField(await Refused($"{page}&handler=Save", page, ("Label", " ")), "Label", "Please enter a name.");
        Assert.Equal(source, await flow.Post($"{page}&handler=Save", page, ("Label", "Branch office")));
        var saved = Config.Current.Sources.Single(s => s.Id == cloud.Id).Entries.Single();
        Assert.Equal(("Branch office", "host-1", "203.0.113.80"), (saved.Label, saved.InterfaceName, saved.CurrentIp));

        Assert.Equal(source, await flow.Post($"{page}&handler=Delete", page));
        Assert.Empty(Config.Current.Sources.Single(s => s.Id == cloud.Id).Entries);
    }

    [Fact]
    public async Task A_router_source_shows_the_values_for_the_router()
    {
        var push = new SourceGroup { Name = "Router", Kind = SourceKind.Push, Push = new PushSettings { Token = "router-token" }, Entries = [new SourceEntry { Label = "Pushed IP" }] };
        Config.Mutate(c => c.Sources.Add(push));
        var admin = await _app.AdminAsync();

        var html = WebUtility.HtmlDecode(await admin.GetStringAsync($"/Sources/Edit?id={push.Id}"));
        Assert.Contains("http://localhost/nic/update?token=router-token&ipv4=<ipaddr>&ipv6=<ip6addr>", html);
        Assert.Contains(">localhost/update?token=%p&ipv4=%i<", html);          // UniFi wants the server without the scheme
        Assert.Contains("http://localhost/api/update?token=router-token&ipv4=<your-ipv4>&ipv6=<your-ipv6>", html);
        Assert.Contains("Open Matddns by an address the router can reach", html); // opened as localhost

        // with a dynamic rule the router names its record
        Config.Mutate(c => c.Rules.Add(new Rule { Dynamic = true, DynamicSourceId = push.Id, DynamicZone = "example.org", DynamicPrefix = "dyn" }));
        html = WebUtility.HtmlDecode(await admin.GetStringAsync($"/Sources/Edit?id={push.Id}"));
        Assert.Contains("http://localhost/nic/update?token=router-token&hostname=<domain>&ipv4=<ipaddr>&ipv6=<ip6addr>", html);
        Assert.Contains(">localhost/update?token=%p&hostname=%h&ipv4=%i<", html);
        Assert.Contains("http://localhost/update?token=router-token&hostname=<name>.dyn.example.org&myip=%i", html);
    }

    [Fact]
    public async Task Domain_forms_redirect_to_pages_that_exist()
    {
        var flow = new Flow(await _app.AdminAsync());

        var created = await flow.Post("/Domains/Edit?handler=Create", "/Domains/Edit", ("Name", "Flow domains"), ("Kind", "DynDns"), ("DynUrl", "https://example.org/update?h={hostname}"));
        Assert.StartsWith("/Domains/Record?group=", created); // a group is nothing without a record
        var id = Flow.IdOf(created);
        var form = $"/Domains/Edit?id={id}";
        var record = $"/Domains/Record?group={id}";

        Assert.Equal(record, await flow.Post($"{record}&handler=Save", record, ("Type", "A"), ("Hostname", "flow.example.com"), ("next", "true")));
        Assert.Equal(form, await flow.Post($"{record}&handler=Save", record, ("Type", "AAAA"), ("Hostname", "flow.example.com")));
        var entry = Config.Current.Domains.First(d => d.Id == id).Entries[0];
        Assert.StartsWith("/Domains/Edit", await flow.Post("/Domains/Edit?handler=Save", form, ("Id", id), ("Name", "Flow domains renamed"), ("DynUrl", "https://example.org/update?h={hostname}")));
        Assert.Equal(form, await flow.Post($"{record}&entry={entry.Id}&handler=Delete", $"{record}&entry={entry.Id}"));
        Assert.Equal(DnsRecordType.AAAA, Config.Current.Domains.First(d => d.Id == id).Entries.Single().Type);
        Assert.Equal("/Domains", await flow.Post("/Domains/Edit?handler=Delete", form, ("Id", id)));
    }

    [Fact]
    public async Task A_refused_domain_group_keeps_what_was_typed()
    {
        var html = await Refused("/Domains/Edit?handler=Create", "/Domains/Edit", ("Name", "Refused group"), ("Kind", "DynDns"), ("DynUrl", "nonsense"), ("DynUser", "me"), ("DynPass", "typed-secret"));

        Assert.Matches("<input[^>]*id=\"DynUrl\"[^>]*aria-invalid=\"true\"", html);
        Assert.Contains("value=\"nonsense\"", html);
        Assert.Contains("value=\"Refused group\"", html);
        Assert.Contains("value=\"me\"", html);
        Assert.DoesNotContain("typed-secret", html);

        AssertRefusedField(await Refused("/Domains/Edit?handler=Create", "/Domains/Edit", ("Name", "Refused group"), ("Kind", "")), "Kind", "Please select a provider.");
        AssertRefusedField(await Refused("/Domains/Edit?handler=Create", "/Domains/Edit", ("Name", "Refused group"), ("Kind", "Hetzner")), "HzToken", "Please enter the API token.");
        Assert.DoesNotContain(Config.Current.Domains, d => d.Name == "Refused group");
    }

    [Fact]
    public async Task A_dyndns_group_is_called_by_its_provider()
    {
        var group = new DomainGroup { Name = "Ducks", Kind = DomainKind.DynDns, DynDns = new DynDnsSettings { UpdateUrl = DynDnsPresets.All.Single(p => p.Key == "duckdns").Url } };
        Config.Mutate(c => c.Domains.Add(group));
        var admin = await _app.AdminAsync();

        Assert.Contains("<span class=\"mat-tag\">DuckDNS</span>", await admin.GetStringAsync("/Domains?q=Ducks"));
        Assert.Matches("<option value=\"duckdns\"[^>]* selected", await admin.GetStringAsync($"/Domains/Edit?id={group.Id}"));
        Assert.Equal("DynDNS", Labels.Provider(new DomainGroup { Kind = DomainKind.DynDns, DynDns = new DynDnsSettings { UpdateUrl = "https://example.org/u" } }));
        Assert.Equal("Cloudflare", Labels.Provider(new DomainGroup { Kind = DomainKind.Cloudflare }));
    }

    [Fact]
    public async Task A_changed_record_keeps_its_rule_and_a_deleted_one_takes_it_along()
    {
        var group = new DomainGroup { Name = "Record page", Kind = DomainKind.Cloudflare, Cloudflare = new CloudflareSettings { ApiToken = "t" } };
        var entry = new DomainEntry { Hostname = "old.example.com", RecordName = "old", Domain = "example.com" };
        group.Entries.Add(entry);
        var rule = new Rule { DomainGroupId = group.Id, DomainEntryId = entry.Id, LastResult = "ok: updated", LastValue = "203.0.113.7", Enabled = false };
        Config.Mutate(c => { c.Domains.Add(group); c.Rules.Add(rule); });
        var flow = new Flow(await _app.AdminAsync());
        var admin = await _app.AdminAsync();
        var page = $"/Domains/Record?group={group.Id}&entry={entry.Id}";

        Assert.Contains("Delete old.example.com (A) and the rule that uses it?", await admin.GetStringAsync(page));
        Assert.Contains("value=\"example.com\"", await admin.GetStringAsync($"/Domains/Record?group={group.Id}")); // one more record is usually in the same zone

        Assert.Equal(page, await flow.Post($"{page}&handler=Save", page, ("RecordName", "@"), ("DomainZone", "example.com"), ("Type", "AAAA")));
        var saved = Config.Current.Domains.Single(d => d.Id == group.Id).Entries.Single();
        Assert.Equal((entry.Id, "example.com", DnsRecordType.AAAA, "@"), (saved.Id, saved.Hostname, saved.Type, saved.RecordName));
        Assert.Null(Config.Current.Rules.Single(r => r.Id == rule.Id).LastResult); // writes the new name

        await flow.Post($"{page}&handler=Delete", page);
        Assert.DoesNotContain(Config.Current.Rules, r => r.Id == rule.Id);
        Assert.Empty(Config.Current.Domains.Single(d => d.Id == group.Id).Entries);
    }

    [Fact]
    public async Task Records_tell_the_state_of_their_rule()
    {
        var group = new DomainGroup { Name = "Record states", Kind = DomainKind.DynDns, DynDns = new DynDnsSettings { UpdateUrl = "https://example.org/u" } };
        group.Entries.Add(new DomainEntry { Hostname = "fails.example.com" });
        group.Entries.Add(new DomainEntry { Hostname = "free.example.com" });
        Config.Mutate(c =>
        {
            c.Domains.Add(group);
            c.Rules.Add(new Rule { DomainGroupId = group.Id, DomainEntryId = group.Entries[0].Id, LastResult = "err: badauth", LastRun = DateTime.UtcNow, FailCount = 9 });
        });
        var admin = await _app.AdminAsync();

        foreach (var page in new[] { "/Domains?q=Record+states", $"/Domains/Edit?id={group.Id}" })
        {
            var html = await admin.GetStringAsync(page);
            Assert.Contains("The provider refused the username or password.", html);
            Assert.Contains("No rule", html);
            Assert.Contains($"/Domains/Record?group={group.Id}&amp;entry={group.Entries[1].Id}", html);
        }
        var link = $"/Rules/Edit?record={group.Id}:{group.Entries[1].Id}";
        Assert.Contains(link, await admin.GetStringAsync($"/Domains/Edit?id={group.Id}"));
        Assert.Matches($"<option value=\"{group.Id}:{group.Entries[1].Id}\"[^>]* selected", await admin.GetStringAsync(link));
    }

    [Fact]
    public async Task Rule_forms_redirect_to_pages_that_exist()
    {
        var flow = new Flow(await _app.AdminAsync());
        var config = Config;

        var sourceLocation = await flow.Post("/Sources/Edit?handler=Create", "/Sources/Edit", ("Name", "Rule flow source"), ("Kind", "Static"), ("IntervalSeconds", "60"), ("StaticIp", "203.0.113.60"));
        var domainLocation = await flow.Post("/Domains/Edit?handler=Create", "/Domains/Edit", ("Name", "Rule flow domain"), ("Kind", "DynDns"), ("DynUrl", "https://example.org/update"));
        var sourceId = Flow.IdOf(sourceLocation);
        var domainId = Flow.IdOf(domainLocation);
        await flow.Post($"/Domains/Record?group={domainId}&handler=Save", domainLocation, ("Type", "A"), ("Hostname", "rule-flow.example.com"));
        var entryId = config.Read(c => c.Domains.First(d => d.Id == domainId).Entries.Single().Id);
        var sourceEntryId = config.Read(c => c.Sources.First(s => s.Id == sourceId).Entries.FirstOrDefault()?.Id) ?? "se-flow";

        var created = await flow.Post("/Rules/Edit?handler=Create", "/Rules/Edit", ("OnChange", "true"), ("IntervalSeconds", "300"), ("DomainEntryRef", $"{domainId}:{entryId}"),
            ("ValidationPort", "443"), ("SourceEntryIdsInOrder", sourceEntryId), ("CnameTargets", ""), ("Enabled", "true"));
        var ruleId = Flow.IdOf(created);
        var form = $"/Rules/Edit?id={ruleId}";

        Assert.StartsWith("/Rules/Edit", await flow.Post("/Rules/Edit?handler=Save", form, ("Id", ruleId), ("OnChange", "true"), ("IntervalSeconds", "120"), ("Enabled", "true"),
            ("DomainEntryRef", $"{domainId}:{entryId}"), ("ValidateTcp", "true"), ("ValidationPort", "8443"), ("SourceEntryIdsInOrder", sourceEntryId), ("CnameTargets", "")));
        Assert.StartsWith("/Rules/Edit", await flow.Post("/Rules/Edit?handler=RunNow", form, ("Id", ruleId)));
        Assert.Equal("/Rules", await flow.Post("/Rules/Edit?handler=Delete", form, ("Id", ruleId)));
    }

    [Fact]
    public async Task A_rule_is_saved_in_one_form_with_its_sources_in_order()
    {
        var first = new SourceGroup { Name = "First line", Kind = SourceKind.Static, Entries = [new SourceEntry { Label = "Static IP", CurrentIp = "203.0.113.71" }] };
        var second = new SourceGroup { Name = "Second line", Kind = SourceKind.Static, Entries = [new SourceEntry { Label = "Static IP", CurrentIp = "203.0.113.72" }] };
        var group = new DomainGroup { Name = "One form", Kind = DomainKind.Cloudflare, Cloudflare = new CloudflareSettings { ApiToken = "t" } };
        group.Entries.Add(new DomainEntry { Hostname = "taken.example.com", RecordName = "taken", Domain = "example.com" });
        group.Entries.Add(new DomainEntry { Hostname = "alias.example.com", RecordName = "alias", Domain = "example.com", Type = DnsRecordType.CNAME });
        Config.Mutate(c =>
        {
            c.Sources.AddRange([first, second]);
            c.Domains.Add(group);
            c.Rules.Add(new Rule { DomainGroupId = group.Id, DomainEntryId = group.Entries[0].Id, Enabled = false });
        });
        var (a, b, alias) = (first.Entries[0].Id, second.Entries[0].Id, $"{group.Id}:{group.Entries[1].Id}");
        const string create = "/Rules/Edit?handler=Create", page = "/Rules/Edit";

        // refused, with everything that was chosen
        AssertRefusedField(await Refused(create, page, ("DomainEntryRef", $"{group.Id}:{group.Entries[0].Id}"), ("IntervalSeconds", "300"), ("SourceEntryIdsInOrder", a), ("CnameTargets", "")),
            "DomainEntryRef", "This record already has a rule.");
        AssertRefusedField(await Refused(create, page, ("DomainEntryRef", alias), ("IntervalSeconds", "300")), "AddSource", "Please add a source.");
        var html = await Refused(create, page, ("DomainEntryRef", alias), ("IntervalSeconds", "5"), ("ValidateTcp", "true"), ("ValidationPort", "70000"),
            ("SourceEntryIdsInOrder", b), ("CnameTargets", "two.example.com"), ("SourceEntryIdsInOrder", a), ("CnameTargets", ""));
        AssertRefusedField(html, "target-1", "Please enter the target, for example target.example.com.");
        AssertRefusedField(html, "IntervalSeconds", "Please enter at least 15 seconds, or 0.");
        AssertRefusedField(html, "ValidationPort", "Please enter a port from 1 to 65535.");
        Assert.Contains("value=\"two.example.com\"", html);
        Assert.True(html.IndexOf($"value=\"{b}\"", StringComparison.Ordinal) < html.IndexOf($"value=\"{a}\"", StringComparison.Ordinal), "the order of the sources is lost");
        Assert.DoesNotContain(Config.Current.Rules, r => r.DomainEntryId == group.Entries[1].Id);

        // saved in one go; a source stands in the list once
        var flow = new Flow(await _app.AdminAsync());
        await flow.Post(create, page, ("DomainEntryRef", alias), ("IntervalSeconds", "0"), ("ValidatePing", "true"),
            ("SourceEntryIdsInOrder", b), ("CnameTargets", "two.example.com."), ("SourceEntryIdsInOrder", a), ("CnameTargets", "one.example.com"), ("SourceEntryIdsInOrder", b), ("CnameTargets", "x.example.com"));
        var rule = Config.Current.Rules.Single(r => r.DomainEntryId == group.Entries[1].Id);
        Assert.Equal([b, a], rule.SourceEntryIdsInOrder);
        Assert.Equal(["two.example.com", "one.example.com"], rule.CnameTargets);
        Assert.Equal((false, 60), (rule.Enabled, rule.IntervalSeconds)); // a ping needs the clock
    }

    [Fact]
    public async Task Dynamic_rule_forms_redirect_to_pages_that_exist()
    {
        var flow = new Flow(await _app.AdminAsync());

        var push = await flow.Post("/Sources/Edit?handler=Create", "/Sources/Edit", ("Name", "Dynamic flow receiver"), ("Kind", "Push"), ("IntervalSeconds", "0"));
        var zone = await flow.Post("/Domains/Edit?handler=Create", "/Domains/Edit", ("Name", "Dynamic flow zone"), ("Kind", "Netcup"), ("NcCustomer", "1"), ("NcKey", "k"), ("NcPass", "p"));

        var created = await flow.Post("/Rules/Dynamic?handler=Create", "/Rules/Dynamic", ("DynamicSourceId", Flow.IdOf(push)), ("DomainGroupId", Flow.IdOf(zone)), ("DynamicZone", "example.com"), ("DynamicPrefix", "dyn"), ("Enabled", "true"));
        var id = Flow.IdOf(created);
        var form = $"/Rules/Dynamic?id={id}";

        Assert.StartsWith("/Rules/Dynamic", await flow.Post("/Rules/Dynamic?handler=Save", form, ("Id", id), ("Enabled", "true"), ("DynamicSourceId", Flow.IdOf(push)), ("DomainGroupId", Flow.IdOf(zone)),
            ("DynamicZone", "example.com"), ("DynamicPrefix", "dynamic")));
        AssertRefusedField(await Refused("/Rules/Dynamic?handler=Save", form, ("Id", id), ("DynamicSourceId", Flow.IdOf(push)), ("DomainGroupId", Flow.IdOf(zone)), ("DynamicZone", "no zone")),
            "DynamicZone", "Please enter the zone, for example example.com.");
        Assert.Equal("dynamic.example.com", Config.Current.Rules.Single(r => r.Id == id).DynamicBaseFqdn);
        Assert.Equal("/Rules", await flow.Post("/Rules/Dynamic?handler=Delete", form, ("Id", id)));
    }

    [Fact]
    public async Task User_forms_redirect_to_the_user_list()
    {
        var flow = new Flow(await _app.AdminAsync());

        Assert.Equal("/Users", await flow.Post("/Users/Edit?handler=Create", "/Users/Edit", ("NewUsername", "flow-user"), ("NewPassword", "flow-password-1")));
        Assert.Equal("/Users", await flow.Post("/Users/Edit?handler=Delete", "/Users/Edit?name=flow-user", ("Name", "flow-user")));
    }

    [Fact]
    public async Task A_refused_user_keeps_the_name_and_never_the_password()
    {
        var html = await Refused("/Users/Edit?handler=Create", "/Users/Edit", ("NewUsername", "short-one"), ("NewPassword", "abc4567"));

        AssertRefusedField(html, "NewPassword", "Please use at least 8 characters.");
        Assert.Contains("value=\"short-one\"", html);
        Assert.DoesNotContain("abc4567", html);
        AssertRefusedField(await Refused("/Users/Edit?handler=Create", "/Users/Edit", ("NewUsername", "ADMIN"), ("NewPassword", "long-enough-1")), "NewUsername", "There is already a user ADMIN.");
        Assert.DoesNotContain(Config.Current.Users, u => u.Username == "short-one");
    }

    [Fact]
    public async Task An_unknown_item_goes_back_to_its_list()
    {
        var admin = await _app.AdminAsync();

        foreach (var (page, list) in new[] { ("/Sources/Edit?id=nope", "/Sources"), ("/Domains/Edit?id=nope", "/Domains"), ("/Rules/Edit?id=nope", "/Rules"),
                                              ("/Rules/Dynamic?id=nope", "/Rules"), ("/Users/Edit?name=nope", "/Users"),
                                              ("/Domains/Record", "/Domains"), ("/Domains/Record?group=nope", "/Domains"), ("/Sources/Gateway?source=nope", "/Sources") })
        {
            var response = await admin.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{page} answered {(int)response.StatusCode}");
            Assert.Equal(list, response.Headers.Location!.ToString());
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(list)).StatusCode);
        }
    }

    [Fact]
    public async Task System_settings_are_saved_and_the_page_is_shown_again()
    {
        var flow = new Flow(await _app.AdminAsync());

        var location = await flow.Post("/System", "/System", ("MinLogLevel", "Info"), ("LogRetentionDays", "14"), ("TimeZone", ""));

        Assert.StartsWith("/System", location);
    }
}
