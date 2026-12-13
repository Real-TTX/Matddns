using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Matddns.Models;
using Matddns.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matddns.Tests;

/// <summary>Schema v3: an install of the last release (v2) and an old one (v0) upgrade at the start without losing anything.</summary>
public class SchemaV3MigrationTests
{
    /// <summary>A config.json as the release before this one wrote it (schema 2): no switches of the log, no region block.</summary>
    private const string ReleaseV2 = """
        {
          "schemaVersion": 2,
          "users": [ { "username": "matthias", "passwordHash": "v2$600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=" } ],
          "settings": { "minLogLevel": "Warn", "logRetentionDays": 30, "timeZone": "Europe/Berlin", "anonymousDashboard": true,
                        "notifications": { "onChange": false, "webhook": { "enabled": true, "url": "https://ntfy.sh/topic", "format": "Ntfy" } } },
          "sources": [ { "id": "s1", "name": "Home", "kind": "PublicIp", "intervalSeconds": 120,
                         "entries": [ { "id": "e1", "label": "Public IP", "currentIp": "198.51.100.7" } ] } ],
          "domains": [ { "id": "d1", "name": "CF", "kind": "Cloudflare", "cloudflare": { "apiToken": "tok" },
                         "entries": [ { "id": "r1", "hostname": "home.example.com", "type": "A", "domain": "example.com", "recordName": "home" } ] } ],
          "rules": [ { "id": "x1", "domainGroupId": "d1", "domainEntryId": "r1", "sourceEntryIdsInOrder": [ "e1" ], "lastValue": "198.51.100.7", "lastResult": "ok: updated" } ]
        }
        """;

    [Fact]
    public void A_v2_config_gets_the_new_switches_on_and_keeps_everything_else()
    {
        using var env = new TestEnvironment(ReleaseV2);

        var c = env.Config.Current;
        Assert.Equal(3, c.SchemaVersion);
        Assert.True(c.Settings.LogEnabled);
        Assert.True(c.Settings.LiveLogEnabled);
        Assert.True(c.Settings.HistoryEnabled);
        Assert.False(c.Settings.RegionBlock.Enabled);
        Assert.Empty(c.Settings.RegionBlock.Countries);

        // nothing else moved
        Assert.Equal("matthias", c.Users.Single().Username);
        Assert.Equal(Services.LogLevel.Warn, c.Settings.MinLogLevel);
        Assert.Equal(30, c.Settings.LogRetentionDays);
        Assert.Equal("Europe/Berlin", c.Settings.TimeZone);
        Assert.True(c.Settings.AnonymousDashboard);
        Assert.False(c.Settings.Notifications.OnChange);
        Assert.Equal("https://ntfy.sh/topic", c.Settings.Notifications.Webhook.Url);
        Assert.Equal("198.51.100.7", c.Sources.Single().Entries.Single().CurrentIp);
        Assert.Equal("tok", c.Domains.Single().Cloudflare!.ApiToken);
        Assert.Equal("198.51.100.7", c.Rules.Single().LastValue);

        // and it is written down: the next start reads schema 3 with the switches spelled out
        using var saved = JsonDocument.Parse(File.ReadAllText(env.Paths.ConfigFile));
        Assert.Equal(3, saved.RootElement.GetProperty("schemaVersion").GetInt32());
        var settings = saved.RootElement.GetProperty("settings");
        Assert.True(settings.GetProperty("logEnabled").GetBoolean());
        Assert.False(settings.GetProperty("regionBlock").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void A_v3_config_keeps_switches_that_are_off()
    {
        using var env = new TestEnvironment("""{ "schemaVersion": 3, "settings": { "logEnabled": false, "historyEnabled": false, "regionBlock": { "enabled": true, "countries": [ "DE" ] } } }""");

        var s = env.Config.Current.Settings;
        Assert.False(s.LogEnabled);
        Assert.True(s.LiveLogEnabled); // missing = the default
        Assert.False(s.HistoryEnabled);
        Assert.True(s.RegionBlock.Enabled);
        Assert.Equal(["DE"], s.RegionBlock.Countries);
    }

    [Fact]
    public void A_null_section_of_a_hand_edited_file_is_made_whole()
    {
        using var env = new TestEnvironment("""{ "schemaVersion": 3, "settings": { "regionBlock": null, "notifications": null } }""");

        Assert.NotNull(env.Config.Current.Settings.RegionBlock);
        Assert.NotNull(env.Config.Current.Settings.Notifications.Mail);
    }

    [Fact]
    public void An_import_of_a_v2_export_is_migrated_too()
    {
        using var env = new TestEnvironment();

        var result = env.Config.Import(ReleaseV2);

        Assert.Equal(1, result.Rules);
        Assert.True(env.Config.Current.Settings.LogEnabled);
        Assert.NotNull(env.Config.Current.Settings.RegionBlock);
    }
}

/// <summary>The runtime state (when a source was asked, when a rule ran) is not written to config.json with every poll.</summary>
public class StateSaveTests
{
    [Fact]
    public void A_time_stamp_alone_stays_in_memory_until_it_is_flushed()
    {
        using var env = new TestEnvironment();
        env.Config.Mutate(c => c.Sources.Add(new SourceGroup { Id = "s", Name = "S", Entries = { new SourceEntry { Id = "e", CurrentIp = "198.51.100.1" } } }));
        var written = File.GetLastWriteTimeUtc(env.Paths.ConfigFile);
        var bytes = File.ReadAllText(env.Paths.ConfigFile);

        env.Config.MutateState(c =>
        {
            c.Sources[0].Entries[0].LastChecked = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
            return false;
        });

        Assert.True(env.Config.HasUnsavedState);
        Assert.Equal(bytes, File.ReadAllText(env.Paths.ConfigFile));
        Assert.Equal(new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc), env.Config.Current.Sources[0].Entries[0].LastChecked); // in memory it is there

        env.Config.Flush();
        Assert.False(env.Config.HasUnsavedState);
        Assert.Contains("2026-11-30T08:00:00Z", File.ReadAllText(env.Paths.ConfigFile));
        Assert.True(File.GetLastWriteTimeUtc(env.Paths.ConfigFile) >= written);
    }

    [Fact]
    public void A_change_that_matters_is_written_at_once_and_raises_Changed()
    {
        using var env = new TestEnvironment();
        env.Config.Mutate(c => c.Sources.Add(new SourceGroup { Id = "s", Name = "S", Entries = { new SourceEntry { Id = "e" } } }));
        var raised = 0;
        env.Config.Changed += () => raised++;

        env.Config.MutateState(c =>
        {
            c.Sources[0].Entries[0].CurrentIp = "203.0.113.5";
            return true;
        });

        Assert.False(env.Config.HasUnsavedState);
        Assert.Contains("203.0.113.5", File.ReadAllText(env.Paths.ConfigFile));
        Assert.Equal(1, raised);
    }

    [Fact]
    public void The_fingerprints_tell_an_address_or_a_result_from_a_time_stamp()
    {
        var group = new SourceGroup { Entries = { new SourceEntry { Id = "e", CurrentIp = "198.51.100.1" } } };
        var before = Services.UpdaterService.Fingerprint(group);
        group.Entries[0].LastChecked = DateTime.UtcNow;
        Assert.Equal(before, Services.UpdaterService.Fingerprint(group));
        group.Entries[0].LastError = "down";
        Assert.NotEqual(before, Services.UpdaterService.Fingerprint(group));

        var rule = new Rule { LastResult = "ok: unchanged" };
        var ruleBefore = Services.UpdaterService.Fingerprint(rule);
        rule.LastRun = DateTime.UtcNow;
        Assert.Equal(ruleBefore, Services.UpdaterService.Fingerprint(rule));
        rule.FailCount = 1;
        Assert.NotEqual(ruleBefore, Services.UpdaterService.Fingerprint(rule));
    }
}

/// <summary>Log off writes nothing; the errors of the day come from memory; the history can be off and still tell a change.</summary>
public class LogAndHistorySwitchTests
{
    [Fact]
    public void With_the_log_off_nothing_is_written_kept_or_streamed()
    {
        using var env = new TestEnvironment();
        var feed = new LiveFeed(env.Config);
        var log = new LogService(env.Paths, env.Config, feed);
        using var stream = feed.Subscribe(log: true)!;
        env.Config.Mutate(c => c.Settings.LogEnabled = false);
        while (stream.Reader.TryRead(out _)) { } // the "state" of the change itself

        log.Log(Services.LogLevel.Error, "test", "must not appear");

        Assert.False(File.Exists(env.Paths.LogFile) && File.ReadAllText(env.Paths.LogFile).Contains("must not appear"));
        Assert.Empty(log.Recent(10));
        Assert.Equal(0, log.ErrorsSince(DateTime.UtcNow.AddHours(-1)));
        Assert.False(stream.Reader.TryRead(out _));
    }

    [Fact]
    public void Errors_of_the_last_day_are_counted_from_memory_and_found_again_after_a_restart()
    {
        using var env = new TestEnvironment();
        File.WriteAllLines(env.Paths.LogFile,
        [
            $"{DateTime.UtcNow.AddDays(-3):yyyy-MM-ddTHH:mm:ssZ}\tError\tsrc\told error",
            $"{DateTime.UtcNow.AddHours(-2):yyyy-MM-ddTHH:mm:ssZ}\tError\tsrc\trecent error",
            $"{DateTime.UtcNow.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}\tInfo\tsrc\tinfo",
        ]);
        var log = new LogService(env.Paths, env.Config);

        Assert.Equal(1, log.ErrorsSince(DateTime.UtcNow.AddHours(-24)));
        Assert.Equal("recent error", log.LastError!.Message);

        log.Log(Services.LogLevel.Error, "rule", "new error");
        Assert.Equal(2, log.ErrorsSince(DateTime.UtcNow.AddHours(-24)));
        Assert.Equal("new error", log.LastError!.Message);

        log.Clear();
        Assert.Equal(0, log.ErrorsSince(DateTime.UtcNow.AddHours(-24)));
        Assert.Null(log.LastError);
    }

    [Fact]
    public void A_new_entry_is_streamed_to_a_page_that_asked_for_the_log_only()
    {
        using var env = new TestEnvironment();
        var feed = new LiveFeed(env.Config);
        var log = new LogService(env.Paths, env.Config, feed);
        using var logPage = feed.Subscribe(log: true)!;
        using var dashboard = feed.Subscribe(log: false)!;

        log.Log(Services.LogLevel.Info, "test", "hello");

        Assert.True(logPage.Reader.TryRead(out var e));
        Assert.Equal("hello", e!.Entry!.Message);
        Assert.False(dashboard.Reader.TryRead(out _));
    }

    [Fact]
    public void Switching_the_live_log_off_ends_the_open_streams_and_refuses_new_ones()
    {
        using var env = new TestEnvironment();
        var feed = new LiveFeed(env.Config);
        var stream = feed.Subscribe(log: false)!;

        env.Config.Mutate(c => c.Settings.LiveLogEnabled = false);

        Assert.True(stream.Reader.Completion.IsCompleted);
        Assert.Null(feed.Subscribe(log: false));
        Assert.Equal(0, feed.Count);
    }

    [Fact]
    public void The_live_feed_takes_a_limited_number_of_streams()
    {
        using var env = new TestEnvironment();
        var feed = new LiveFeed(env.Config);
        var streams = Enumerable.Range(0, LiveFeed.MaxSubscribers).Select(_ => feed.Subscribe(log: false)).ToList();

        Assert.All(streams, Assert.NotNull);
        Assert.Null(feed.Subscribe(log: false));
        streams[0]!.Dispose();
        Assert.NotNull(feed.Subscribe(log: false));
    }

    [Fact]
    public void With_the_history_off_a_change_is_told_but_not_kept()
    {
        using var env = new TestEnvironment();
        var history = new HistoryService(env.Paths, env.Config);
        history.Record("r", "home.example.com", "A", "198.51.100.1", "Home");
        env.Config.Mutate(c => c.Settings.HistoryEnabled = false);

        var change = history.Record("r", "home.example.com", "A", "198.51.100.2", "Home");

        Assert.NotNull(change);
        Assert.Equal("198.51.100.1", change!.Previous); // a notification still says what it was
        Assert.Single(history.All());                  // but the history did not grow
        Assert.DoesNotContain("198.51.100.2", File.ReadAllText(Path.Combine(env.DataDirectory, "history.jsonl")));
        Assert.Null(history.Record("r", "home.example.com", "A", "198.51.100.2", "Home")); // and a rewrite is still no change
    }

    [Fact]
    public void Clearing_the_history_keeps_the_last_values()
    {
        using var env = new TestEnvironment();
        var history = new HistoryService(env.Paths, env.Config);
        history.Record("r", "home.example.com", "A", "198.51.100.1", "Home");

        history.Clear();

        Assert.Empty(history.All());
        Assert.Empty(new HistoryService(env.Paths, env.Config).All());
        Assert.Null(history.Record("r", "home.example.com", "A", "198.51.100.1", "Home"));
    }

    [Fact]
    public void A_full_history_is_appended_and_compacted_now_and_then_not_rewritten_with_every_change()
    {
        using var env = new TestEnvironment();
        var history = new HistoryService(env.Paths, env.Config);
        for (var i = 0; i < HistoryService.MaxEntries + 10; i++)
            history.Record("r", "home.example.com", "A", $"10.0.{i / 250}.{i % 250}", null);

        Assert.Equal(HistoryService.MaxEntries, history.All().Count);
        Assert.Equal(HistoryService.MaxEntries + 10, File.ReadAllLines(Path.Combine(env.DataDirectory, "history.jsonl")).Length); // appended, not yet compacted
        Assert.Equal(HistoryService.MaxEntries, new HistoryService(env.Paths, env.Config).All().Count); // a restart keeps the newest
    }
}

/// <summary>The settings of the log, the live log and the history on the System page and through the platform API.</summary>
public sealed class LogSettingsSiteTests(MatddnsFactory site) : IClassFixture<MatddnsFactory>
{
    [Fact]
    public async Task The_live_stream_needs_a_sign_in_and_is_204_when_it_is_off()
    {
        Assert.Equal(HttpStatusCode.Redirect, (await site.Anonymous().GetAsync("/live")).StatusCode);

        var browser = site.Browser();
        var form = await browser.GetStringAsync("/Login?local=1");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Login?local=1", form)).StatusCode);
        site.Configure(c => c.Settings.LiveLogEnabled = false);
        try
        {
            Assert.Equal(HttpStatusCode.NoContent, (await browser.GetAsync("/live")).StatusCode);
        }
        finally { site.Configure(c => c.Settings.LiveLogEnabled = true); }

        using var request = new HttpRequestMessage(HttpMethod.Get, "/live?log=1");
        using var response = await browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        Assert.Equal("retry: 5000", await reader.ReadLineAsync());

        site.Services.GetRequiredService<LogService>().Log(Services.LogLevel.Info, "test", "streamed entry");
        string? line;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        do line = await reader.ReadLineAsync(timeout.Token);
        while (line != null && !line.StartsWith("data: {\"time\"", StringComparison.Ordinal));
        Assert.Contains("streamed entry", line);
    }

    [Fact]
    public async Task The_platform_API_switches_the_log_the_live_log_and_the_history()
    {
        var response = await site.Api().PutAsJsonAsync("/api/configure", new { values = new { logEnabled = false, liveLogEnabled = false, historyEnabled = false } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        try
        {
            Assert.False(site.Read(c => c.Settings.LogEnabled));
            Assert.False(site.Read(c => c.Settings.LiveLogEnabled));
            Assert.False(site.Read(c => c.Settings.HistoryEnabled));
            // the switch-off is the last entry the log gets, with who did it
            var last = site.Services.GetRequiredService<LogService>().Recent(1).Single();
            Assert.Contains("log switched off by the platform API", last.Message);
        }
        finally
        {
            await site.Api().PutAsJsonAsync("/api/configure", new { values = new { logEnabled = true, liveLogEnabled = true, historyEnabled = true } });
        }
        Assert.True(site.Read(c => c.Settings.LogEnabled));
    }
}
