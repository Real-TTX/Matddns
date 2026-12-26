using System.Net;
using Matddns.Models;
using Matddns.Services;
using Matddns.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Matddns.Tests;

/// <summary>What the pages say about the state of rules and sources: the words for a failure, a source that never answered, the lines of the log.</summary>
public sealed class UxStateTests : IDisposable
{
    private readonly TestEnvironment _env = new();
    public void Dispose() => _env.Dispose();

    private static (AppConfig Config, Rule Rule) Failed(DomainKind kind, string error)
    {
        var group = new DomainGroup { Name = "Example", Kind = kind, Entries = { new DomainEntry { Hostname = "www.example.dev", Type = DnsRecordType.A } } };
        var rule = new Rule { DomainGroupId = group.Id, DomainEntryId = group.Entries[0].Id, LastResult = "err: " + error, LastError = $"{Labels.Domain(kind)}: {error}", LastValue = "203.0.113.10", FailCount = 4, LastRun = DateTime.UtcNow };
        return (new AppConfig { Domains = { group }, Rules = { rule } }, rule);
    }

    [Theory]
    [InlineData(DomainKind.DynDns, "badauth", "The provider refused the username or password.", true)]
    [InlineData(DomainKind.DynDns, "HTTP 401 Unauthorized", "The provider refused the username or password.", true)]
    [InlineData(DomainKind.DynDns, "nohost", "The provider does not know this record.", false)]
    [InlineData(DomainKind.DynDns, "notfqdn", "The provider does not know this record.", false)]
    [InlineData(DomainKind.DynDns, "!yours", "The provider does not know this record.", false)]
    [InlineData(DomainKind.DynDns, "abuse", "The provider blocked updates for this host.", false)]
    [InlineData(DomainKind.DynDns, "911", "The provider has a fault. Matddns keeps trying.", false)]
    [InlineData(DomainKind.DynDns, "dnserr", "The provider has a fault. Matddns keeps trying.", false)]
    [InlineData(DomainKind.DynDns, "HTTP 502 Bad Gateway", "The provider has a fault. Matddns keeps trying.", false)]
    [InlineData(DomainKind.DynDns, "<interface-response><Err1>Domain name not found</Err1></interface-response>", "The provider says: Domain name not found", false)]
    [InlineData(DomainKind.DynDns, "<html><body>oops</body></html>", "The provider answered with an error page.", false)]
    [InlineData(DomainKind.Cloudflare, "Invalid request headers (6003)", "Cloudflare refused the API token.", true)]
    [InlineData(DomainKind.Cloudflare, "Invalid access token (9109)", "Cloudflare refused the API token.", true)]
    [InlineData(DomainKind.Cloudflare, "Record already exists (81057)", "Cloudflare: Record already exists (81057)", false)] // not known: as it is
    [InlineData(DomainKind.Hetzner, "API token missing", "Hetzner DNS: API token missing", true)]
    public void A_failure_is_told_in_a_sentence_and_leads_to_the_page_that_fixes_it(DomainKind kind, string error, string text, bool credentials)
    {
        var (config, rule) = Failed(kind, error);
        var view = RuleView.Of(rule, config, _env.History);

        Assert.Equal("err", view.State);
        Assert.Equal(text, view.Reason);
        Assert.Equal(credentials ? config.Domains[0] : null, view.FixGroup);
        Assert.Equal($"{Labels.Domain(kind)}: {error}", Labels.ProviderAnswer(rule)); // the words of the provider stay readable
        Assert.Equal("203.0.113.10", view.Wanted);
        Assert.NotNull(view.NextTry);
    }

    [Theory]
    [InlineData("no source", "No source has a usable address.")]
    [InlineData("target missing", "The record no longer exists.")]
    public void A_rule_without_a_source_or_a_record_says_so(string result, string text)
    {
        var (config, rule) = Failed(DomainKind.DynDns, "badauth");
        rule.LastResult = result;
        Assert.Equal(text, RuleView.Of(rule, config, _env.History).Reason);
    }

    [Theory]
    [InlineData("", "HTTP 502 Bad Gateway")]
    [InlineData("<!DOCTYPE html><html><body>Bad gateway</body></html>", "HTTP 502 Bad Gateway")]
    [InlineData("911", "911")]
    public async Task A_DynDNS_answer_without_words_is_told_by_its_status(string body, string expected)
    {
        var http = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent(body) });
        var updater = TestUpdater.Create(_env, http);
        var (_, ruleId) = TestUpdater.StaticToDynDns(_env, "203.0.113.10");

        await updater.RunNowAsync(default);

        Assert.Equal("err: " + expected, _env.Config.Current.Rules.Single(r => r.Id == ruleId).LastResult);
    }

    [Fact]
    public void Rules_are_listed_by_what_needs_a_look()
    {
        var first = new SourceGroup { Name = "Home fibre", Kind = SourceKind.Static, Entries = { new SourceEntry { Label = "Static IP" } } };
        var second = new SourceGroup { Name = "LTE backup", Kind = SourceKind.Static, Entries = { new SourceEntry { Label = "Static IP" } } };
        var group = new DomainGroup { Name = "Example" };
        var config = new AppConfig { Sources = { first, second }, Domains = { group } };
        Rule Add(string host, string? result, string? used, bool enabled = true)
        {
            var entry = new DomainEntry { Hostname = host };
            group.Entries.Add(entry);
            var rule = new Rule { DomainGroupId = group.Id, DomainEntryId = entry.Id, Enabled = enabled, LastResult = result, LastUsedSourceId = used, LastValue = "203.0.113.9", SourceEntryIdsInOrder = { first.Entries[0].Id, second.Entries[0].Id } };
            config.Rules.Add(rule);
            return rule;
        }
        Add("off.example.com", null, null, enabled: false);
        Add("ok.example.com", "ok: updated", first.Entries[0].Id);
        Add("new.example.com", null, null);
        Add("failover.example.com", "ok: updated", second.Entries[0].Id);
        Add("bad.example.com", "err: nohost", first.Entries[0].Id);

        var all = RuleView.All(config, _env.History);

        Assert.Equal(["Error", "Pending", "Failover", "In sync", "Disabled"], all.Select(v => v.StateText));
        Assert.Equal("LTE backup", all[2].Source);
        Assert.Equal("Instead of Home fibre", all[2].OtherSources);
        Assert.Equal("Fallback: LTE backup", all[3].OtherSources);
        Assert.Equal("203.0.113.9", all[3].Address);
    }

    [Theory]
    [InlineData("Login failed. UniFi-OS /api/auth/login: no response (No route to host (10.0.0.1:443)); Legacy /api/login: no response (No route to host (10.0.0.1:443)).", "The source does not answer.")]
    [InlineData("Login failed. UniFi-OS /api/auth/login: 401 Unauthorized; Legacy /api/login: no response (timed out).", "The source refused the username or password.")]
    [InlineData("Login failed. UniFi-OS /api/auth/login: 500 InternalServerError; Legacy /api/login: no response (timed out).", null)]
    [InlineData("Response status code does not indicate success: 502 (Bad Gateway).", "The source has a fault (HTTP 502).")]
    [InlineData("401 — key rejected. Use a Site Manager key (unifi.ui.com → API), not a local console key.", "The UniFi cloud refused the key. Use a key of the Site Manager.")]
    [InlineData("403 — token rejected by the remote instance.", "The other Matddns refused the token.")]
    [InlineData("no lease", "The connection has no address.")]
    [InlineData("something new", null)]
    public void The_error_of_a_source_is_told_in_a_sentence(string error, string? text) => Assert.Equal(text ?? error, Labels.SourceReason(error));

    [Fact]
    public async Task A_source_that_never_answered_is_an_error_and_the_log_says_it_once()
    {
        var up = false;
        var http = new StubHandler(_ => up
            ? new HttpResponseMessage { Content = new StringContent("""{"sources":[{"name":"Home","entries":[{"label":"WAN","ip":"198.51.100.7"}]}]}""") }
            : new HttpResponseMessage(HttpStatusCode.BadGateway));
        var attempts = new SourceAttempts();
        var updater = TestUpdater.Create(_env, http, attempts: attempts);
        var peer = new SourceGroup { Name = "Branch", Kind = SourceKind.Matddns, IntervalSeconds = 0, Matddns = new MatddnsLinkSettings { BaseUrl = "https://peer.example.com", Token = "t" } };
        _env.Config.Mutate(c => c.Sources.Add(peer));

        await updater.RunNowAsync(default);
        var group = _env.Config.Current.Sources.Single();
        Assert.Empty(group.Entries);
        Assert.Equal("err", Labels.State(group, attempts.Of(group.Id)));
        Assert.Equal((1, 0), Navigation.Problems(_env.Config.Current, attempts, _env.History));

        // asked twice more (a source without an entry is only due again after a while, one whose entry was never checked is due at once)
        void Due() => _env.Config.Mutate(c => c.Sources[0].Entries = [new SourceEntry { InterfaceName = "Home/WAN" }]);
        for (var i = 0; i < 2; i++) { Due(); await updater.RunNowAsync(default); }
        Assert.Single(_env.Log.Recent(50), e => e.Level == Services.LogLevel.Error && e.Source == "src:Branch");

        up = true;
        Due();
        await updater.RunNowAsync(default);

        Assert.Equal("ok", Labels.State(_env.Config.Current.Sources.Single(), attempts.Of(group.Id)));
        Assert.Contains(_env.Log.Recent(50), e => e.Level == Services.LogLevel.Info && e.Message == "Branch answers again.");
    }

    [Fact]
    public async Task Check_now_asks_a_source_without_addresses_at_once()
    {
        var asked = 0;
        var http = new StubHandler(_ => { asked++; return new HttpResponseMessage(HttpStatusCode.BadGateway); });
        var attempts = new SourceAttempts();
        var updater = TestUpdater.Create(_env, http, attempts: attempts);
        var peer = new SourceGroup { Name = "Branch", Kind = SourceKind.Matddns, IntervalSeconds = 3600, Matddns = new MatddnsLinkSettings { BaseUrl = "https://peer.example.com", Token = "t" } };
        _env.Config.Mutate(c => c.Sources.Add(peer));

        await updater.RunNowAsync(default);
        await updater.RunNowAsync(default);
        Assert.Equal(1, asked); // waits for its interval

        attempts.AskAgain(peer.Id);
        await updater.RunNowAsync(default);
        await updater.RunNowAsync(default);
        Assert.Equal(2, asked); // once more, not in every pass
    }

    [Fact]
    public async Task A_new_gateway_is_one_the_key_sees_and_the_source_does_not_have()
    {
        var http = new StubHandler(_ => new HttpResponseMessage { Content = new StringContent("""
            {"data":[{"id":"host-1","reportedState":{"name":"Branch","wans":[{"ipv4":"9.9.9.1"}]}},{"id":"host-2","reportedState":{"name":"Office","wans":[{"ipv4":"9.9.9.2"}]}}]}
            """) });
        var cloud = new SourceGroup { Name = "Cloud", Kind = SourceKind.UnifiCloud, UnifiCloud = new UnifiCloudSettings { ApiKey = "k" }, Entries = [new SourceEntry { InterfaceName = "host-1", Label = "Branch" }] };
        _env.Config.Mutate(c => c.Sources.Add(cloud));
        Matddns.Pages.Sources.GatewayModel Page() => new(_env.Config, new UnifiCloudClient(new StubHttpClientFactory(http)));

        var form = Page();
        await form.OnGetAsync(cloud.Id, null, default);
        Assert.Equal("Office", Assert.Single(form.Available).Name);

        var refused = Page();
        await refused.OnPostSaveAsync(cloud.Id, null, "host-1", "", default); // already there
        Assert.False(refused.ModelState.IsValid);

        await Page().OnPostSaveAsync(cloud.Id, null, "host-2", "", default);
        Assert.Equal(["host-1", "host-2"], _env.Config.Current.Sources.Single().Entries.Select(e => e.InterfaceName));
        Assert.Equal("Office", _env.Config.Current.Sources.Single().Entries[1].Label);
    }

    [Fact]
    public void A_log_line_names_its_sender_and_links_to_it()
    {
        var (config, rule) = Failed(DomainKind.Cloudflare, "x");
        config.Sources.Add(new SourceGroup { Id = "s1", Name = "Office" });

        LogLine Of(string source, string message = "m") => LogLine.Of(new LogEntry(DateTime.UtcNow, Services.LogLevel.Info, source, message), config);

        Assert.Equal(new LogLine("Rule · www.example.dev", $"/Rules/Edit?id={rule.Id}", "203.0.113.10"), Of("rule:A www.example.dev", "203.0.113.10 (src#0)"));
        Assert.Equal(new LogLine("Source · Office", "/Sources/Edit?id=s1", "m"), Of("src:Office"));
        Assert.Equal(new LogLine("Source · Gone", null, "m"), Of("src:Gone"));
        Assert.Equal(new LogLine("updater", null, "m"), Of("updater"));
    }

    [Fact]
    public void Only_the_password_of_a_fresh_install_is_the_default_one()
    {
        var auth = _env.Auth;
        Assert.True(auth.HasDefaultPassword(new UserAccount { Username = "a", PasswordHash = auth.Hash("admin") }));
        Assert.False(auth.HasDefaultPassword(new UserAccount { Username = "a", PasswordHash = auth.Hash("another one") }));
        Assert.False(auth.HasDefaultPassword(new UserAccount { Username = "a", PasswordHash = "" })); // signs in through MatIdentity only
    }

    [Theory]
    [InlineData(5, "just now")]
    [InlineData(4 * 60, "4 min ago")]
    [InlineData(3 * 3600 + 60, "3 h ago")]
    [InlineData(2 * 86400 + 60, "2 d ago")]
    public void A_time_is_told_relative(int secondsAgo, string text) => Assert.Equal(text, new TimeZoneService(_env.Config).Ago(DateTime.UtcNow.AddSeconds(-secondsAgo)));

    [Fact]
    public void An_old_time_is_its_date_and_no_time_is_a_dash()
    {
        var times = new TimeZoneService(_env.Config);
        var old = DateTime.UtcNow.AddDays(-8);
        Assert.Equal(times.Format(old, "yyyy-MM-dd HH:mm"), times.Ago(old));
        Assert.Equal("–", times.Ago(null));
    }
}

/// <summary>The same on the pages: the dashboard, the lists, their empty states and the page of an address that does not exist.</summary>
public sealed class UxPageTests(MatddnsFactory site) : IClassFixture<MatddnsFactory>
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MatddnsFactory, Task<HttpClient>> Sessions = new();

    private Task<HttpClient> AdminAsync() => Sessions.GetValue(site, async s =>
    {
        var browser = s.Browser();
        var form = await browser.GetStringAsync("/Login?local=1");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Login?local=1", form)).StatusCode);
        return browser;
    });

    private static async Task<(HttpStatusCode Status, string Body)> OpenAsync(HttpClient browser, string url, string accept = "text/html")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd(accept);
        using var response = await browser.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_address_that_does_not_exist_gets_a_page_and_a_machine_its_empty_answer()
    {
        var browser = await AdminAsync();

        var page = await OpenAsync(browser, "/nope");
        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.Contains("This address does not exist.", page.Body);

        Assert.DoesNotContain("<html", (await OpenAsync(browser, "/nope", "application/json")).Body);
        Assert.DoesNotContain("<html", (await OpenAsync(browser, "/api/nope")).Body);
        Assert.Equal(HttpStatusCode.Redirect, (await OpenAsync(site.Anonymous(), "/nope")).Status); // to the sign-in, as before
    }

    [Fact]
    public async Task A_source_that_never_answered_needs_attention_on_every_page_but_not_in_the_api()
    {
        Sample.Seed(site, c => c.Sources.Add(new SourceGroup { Id = "silent", Name = "Silent gateway", Kind = SourceKind.Unifi }));
        var browser = await AdminAsync();
        var before = await (await site.Api().GetAsync("/api/state")).Content.ReadAsStringAsync();
        site.Services.GetRequiredService<SourceAttempts>().Failed("silent", "Login failed: no response (10.0.0.1:443)");

        var home = await browser.GetStringAsync("/");
        Assert.Contains("Needs attention", home);
        Assert.Contains("The source does not answer.", home);
        Assert.Contains("1 failing", home);
        Assert.Contains("The source does not answer.", await browser.GetStringAsync("/Sources?status=err"));
        Assert.DoesNotContain("Silent gateway", await browser.GetStringAsync("/Sources?status=pending"));
        Assert.Contains("no response (10.0.0.1:443)", await browser.GetStringAsync("/Sources/Edit?id=silent"));
        Assert.DoesNotContain("10.0.0.1", await (await site.Api().GetAsync("/api/state")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("10.0.0.1", before);
    }

    [Fact]
    public async Task The_public_dashboard_tells_what_fails_without_links_and_without_the_words_of_the_source()
    {
        Sample.Seed(site, c =>
        {
            c.Settings.AnonymousDashboard = true;
            c.Sources.Single(s => s.Id == "fritz").Entries[0].LastError = "strange answer of 10.0.0.1";
        });
        try
        {
            var html = await site.Anonymous().GetStringAsync("/");
            Assert.Contains("Needs attention", html);
            Assert.Contains("The source reports an error.", html);
            Assert.DoesNotContain("10.0.0.1", html);
            Assert.DoesNotContain("href=\"/Sources", html);
            Assert.DoesNotContain("default one", html);
        }
        finally { site.Configure(c => c.Settings.AnonymousDashboard = false); }
    }

    [Fact]
    public async Task The_dashboard_warns_only_the_account_that_has_the_default_password()
    {
        Sample.Seed(site, c =>
        {
            c.Users.RemoveAll(u => u.Username == "anna");
            c.Users.Add(new UserAccount { Username = "anna", PasswordHash = site.Services.GetRequiredService<AuthService>().Hash("another password") });
        });
        Assert.Contains("The password is still the default one.", await (await AdminAsync()).GetStringAsync("/"));

        // an account of its own: a new password ends the sessions of an account
        var anna = site.Browser();
        await SignIn.PostLocalFormAsync(anna, "/Login", await anna.GetStringAsync("/Login"), "anna", "another password");
        var html = await anna.GetStringAsync("/");
        Assert.Contains("Records in sync", html);
        Assert.DoesNotContain("still the default one", html);
    }

    [Theory]
    [InlineData("/Sources", "No sources yet", "href=\"/Sources/Edit\"")]
    [InlineData("/Domains", "No domains yet", "href=\"/Domains/Edit\"")]
    [InlineData("/Rules", "No rules yet", "href=\"/Rules/Edit\"")]
    [InlineData("/Rules/Edit", "A rule needs a record.", "href=\"/Domains/Edit\"")]
    [InlineData("/Rules/Dynamic", "A dynamic rule needs a source of the type DynDNS Server.", "href=\"/Sources/Edit\"")]
    public async Task An_empty_page_names_what_is_missing_and_the_one_way_on(string url, string text, string link)
    {
        site.Configure(c => { c.Sources.Clear(); c.Domains.Clear(); c.Rules.Clear(); });
        var html = await (await AdminAsync()).GetStringAsync(url);

        Assert.Contains(text, html);
        Assert.Contains(link, html);
        Assert.DoesNotContain("name=\"q\"", html); // nothing to search in
    }

    [Theory]
    [InlineData("err", "bad.example.com")]
    [InlineData("issue", "bad.example.com")] // its old name in an address that was kept
    [InlineData("failover", "a.example.com")]
    [InlineData("disabled", "c.example.com")]
    public async Task The_rules_are_filtered_by_their_state(string status, string expected)
    {
        Sample.Seed(site, c =>
        {
            c.Domains[0].Entries.Add(new DomainEntry { Id = "rec-bad", Hostname = "bad.example.com", Type = DnsRecordType.A });
            c.Rules.Add(new Rule { Id = "r-bad", DomainGroupId = "cf", DomainEntryId = "rec-bad", SourceEntryIdsInOrder = { "e-home" }, LastResult = "err: Invalid request headers (6003)", LastError = "Cloudflare: Invalid request headers (6003)", FailCount = 1, LastRun = DateTime.UtcNow });
        });
        var html = await (await AdminAsync()).GetStringAsync($"/Rules?status={status}");

        foreach (var name in new[] { "a.example.com", "bad.example.com", "c.example.com" })
        {
            if (name == expected) Assert.Contains($">{name}</a>", html); else Assert.DoesNotContain($">{name}</a>", html);
        }
    }
}
