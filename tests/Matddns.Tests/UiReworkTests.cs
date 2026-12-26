using System.Net;
using Matddns.Models;
using Matddns.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matddns.Tests;

/// <summary>The reworked pages: the dashboard (set-up, Update now, live), the Log page (live, off) and the new tabs of System.</summary>
public sealed class UiReworkTests(MatddnsFactory site) : IClassFixture<MatddnsFactory>
{
    // One session for the whole class: the sign-in page allows 20 requests per 5 minutes and address.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MatddnsFactory, Task<HttpClient>> Sessions = new();

    private Task<HttpClient> AdminAsync() => Sessions.GetValue(site, s => SignInAsync(s));

    private static async Task<HttpClient> SignInAsync(MatddnsFactory s)
    {
        var browser = s.Browser();
        var form = await browser.GetStringAsync("/Login?local=1");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Login?local=1", form)).StatusCode);
        return browser;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string url, string formPage, params (string Key, string Value)[] fields)
    {
        var html = await browser.GetStringAsync(formPage);
        var form = fields.Select(f => KeyValuePair.Create(f.Key, f.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", SignIn.AntiforgeryToken(html)));
        return await browser.PostAsync(url, new FormUrlEncodedContent(form));
    }

    [Fact]
    public async Task A_fresh_install_shows_the_way_through_the_set_up()
    {
        site.Configure(c => { c.Sources.Clear(); c.Domains.Clear(); c.Rules.Clear(); });
        var html = await (await AdminAsync()).GetStringAsync("/");

        Assert.Contains("Get started", html);
        Assert.Contains("href=\"/Sources/Edit\"", html);
        Assert.DoesNotContain("href=\"/Rules/Edit\"", html);      // only the next step has a button
        Assert.DoesNotContain("handler=RunNow", html);            // nothing to update yet
        Assert.DoesNotContain("Records in sync", html);
    }

    [Fact]
    public async Task The_set_up_goes_on_with_the_next_open_step()
    {
        site.Configure(c =>
        {
            c.Sources.Clear(); c.Domains.Clear(); c.Rules.Clear();
            c.Sources.Add(new SourceGroup { Name = "Home", Kind = SourceKind.PublicIp });
        });
        var browser = await AdminAsync();
        var html = await browser.GetStringAsync("/");
        Assert.Contains("href=\"/Domains/Edit\"", html);
        Assert.DoesNotContain("href=\"/Sources/Edit\"", html);

        site.Configure(c => c.Domains.Add(new DomainGroup { Id = "empty", Name = "Example" }));
        Assert.Contains("href=\"/Domains/Record?group=empty\"", await browser.GetStringAsync("/")); // the group is there, its record is missing

        site.Configure(c => c.Domains[0].Entries.Add(new DomainEntry { Hostname = "a.example.com" }));
        Assert.Contains("href=\"/Rules/Edit\"", await browser.GetStringAsync("/"));
    }

    /// <summary>An instance that only serves its sources to another Matddns has no rules: its sources and their errors stay on the first page.</summary>
    [Fact]
    public async Task Sources_without_a_rule_are_shown_below_the_set_up()
    {
        Sample.Seed(site, c =>
        {
            c.Rules.Clear();
            c.Sources[0].Entries[0].LastError = "timeout";
        });
        var html = await (await AdminAsync()).GetStringAsync("/");

        Assert.Contains("Get started", html);
        Assert.Contains("Needs attention", html);
        Assert.Contains("href=\"/Sources/Edit?id=home\"", html);
        Assert.Contains("198.51.100.7", html);                // the public address
        Assert.Contains("Recent IP changes", html);
        Assert.Contains("?handler=RunNow", html);
        Assert.Contains("data-live-state", html);
        Assert.DoesNotContain("Records in sync", html);       // no figures and no list of something that is not there
        Assert.DoesNotContain("No records yet", html);
    }

    [Fact]
    public async Task The_dashboard_of_a_signed_in_person_listens_live_and_offers_Update_now()
    {
        Sample.Seed(site);
        var html = await (await AdminAsync()).GetStringAsync("/");

        Assert.Contains("data-live=\"state\"", html);
        Assert.Contains("data-autorefresh=\"30000\"", html); // the fallback without a connected feed
        Assert.Contains("?handler=RunNow", html);
        Assert.Contains("a.example.com", html);
        Assert.Contains("198.51.100.7", html);                // the public address of the active source
        Assert.DoesNotContain("Get started", html);
    }

    [Fact]
    public async Task The_public_dashboard_has_no_actions_no_links_and_no_live_feed()
    {
        Sample.Seed(site, c => c.Settings.AnonymousDashboard = true);
        try
        {
            var html = await site.Anonymous().GetStringAsync("/");

            Assert.DoesNotContain("data-live=", html);
            Assert.DoesNotContain("handler=RunNow", html);
            Assert.DoesNotContain("/Rules/Edit?id=", html);
            Assert.Contains("a.example.com", html);
        }
        finally { site.Configure(c => c.Settings.AnonymousDashboard = false); }
    }

    [Fact]
    public async Task Without_the_live_log_the_dashboard_reloads_by_the_clock_only()
    {
        site.Configure(c => c.Settings.LiveLogEnabled = false);
        try
        {
            var html = await (await AdminAsync()).GetStringAsync("/");
            Assert.DoesNotContain("data-live=", html);
            Assert.Contains("data-autorefresh=\"30000\"", html);
        }
        finally { site.Configure(c => c.Settings.LiveLogEnabled = true); }
    }

    [Fact]
    public async Task Update_now_starts_a_pass_and_says_so()
    {
        var browser = await AdminAsync();

        var response = await PostAsync(browser, "/?handler=RunNow", "/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(site.Services.GetRequiredService<LogService>().Recent(20), e => e.Message == "update now by admin");
    }

    [Fact]
    public async Task The_log_page_follows_live_and_says_when_the_log_is_off()
    {
        var browser = await AdminAsync();
        site.Services.GetRequiredService<LogService>().Log(Services.LogLevel.Info, "test", "an entry for the table");

        var html = await browser.GetStringAsync("/Log");
        Assert.Contains("data-live=\"log\"", html);
        Assert.Contains("data-live-table=\"50\"", html);
        Assert.DoesNotContain("data-live-table", await browser.GetStringAsync("/Log?level=Error")); // a filtered table is not filled live

        site.Configure(c => c.Settings.LogEnabled = false);
        try
        {
            var off = await browser.GetStringAsync("/Log");
            Assert.Contains("The log is off", off);
            Assert.DoesNotContain("data-live=", off);
        }
        finally { site.Configure(c => c.Settings.LogEnabled = true); }
    }

    [Theory]
    [InlineData("log", "name=\"LiveLogEnabled\"")]
    [InlineData("region", "name=\"Countries\"")]
    [InlineData("connections", "identity.oidc")]
    public async Task System_has_the_tabs_of_the_log_the_region_block_and_the_connections(string tab, string marker)
    {
        var html = await (await AdminAsync()).GetStringAsync($"/System?tab={tab}");

        Assert.Contains($"id=\"panel-{tab}\"", html);
        Assert.Contains(marker, html);
    }

    [Fact]
    public async Task The_log_tab_saves_the_switches()
    {
        var browser = await AdminAsync();

        var saved = await PostAsync(browser, "/System?handler=Log", "/System?tab=log",
            ("LogEnabled", "true"), ("MinLogLevel", "Warn"), ("LogRetentionDays", "7"), ("HistoryEnabled", "false"));
        try
        {
            Assert.Equal("/System?tab=log", saved.Headers.Location!.ToString());
            var s = site.Read(c => c.Settings);
            Assert.True(s.LogEnabled);
            Assert.False(s.LiveLogEnabled); // an unticked box is off
            Assert.False(s.HistoryEnabled);
            Assert.Equal(Services.LogLevel.Warn, s.MinLogLevel);
            Assert.Equal(7, s.LogRetentionDays);
        }
        finally
        {
            site.Configure(c => { c.Settings.LiveLogEnabled = true; c.Settings.HistoryEnabled = true; c.Settings.MinLogLevel = Services.LogLevel.Info; c.Settings.LogRetentionDays = 14; });
        }
    }

    [Fact]
    public async Task The_region_tab_refuses_wrong_codes_and_saves_good_ones()
    {
        var browser = await AdminAsync();

        await PostAsync(browser, "/System?handler=Region", "/System?tab=region", ("Enabled", "true"), ("Mode", "Allow"), ("Countries", "Germany"), ("Updates", "true"));
        Assert.False(site.Read(c => c.Settings.RegionBlock.Enabled));

        await PostAsync(browser, "/System?handler=Region", "/System?tab=region", ("Enabled", "true"), ("Mode", "Block"), ("Countries", "cn ru"), ("Updates", "true"));
        try
        {
            var region = site.Read(c => c.Settings.RegionBlock);
            Assert.True(region.Enabled);
            Assert.Equal(RegionMode.Block, region.Mode);
            Assert.Equal(["CN", "RU"], region.Countries);
            Assert.Contains("CN, RU", await browser.GetStringAsync("/System?tab=region"));
        }
        finally { site.Configure(c => c.Settings.RegionBlock = new RegionBlockSettings()); }
    }
}
