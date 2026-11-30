using System.Net;
using Matddns.Models;
using Matddns.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matddns.Tests;

/// <summary>A country database for the tests: 203.0.113.0/24 is Germany, 198.51.100.0/24 the USA, 192.0.2.0/24 China; 8.8.8.0/24 the USA.</summary>
internal static class Countries
{
    public const string German = "203.0.113.10";
    public const string American = "198.51.100.10";
    public const string Chinese = "192.0.2.10";
    public const string Unknown = "100.200.0.1"; // public, not in the database

    public static string Write(string folder)
    {
        var path = Path.Combine(folder, "countries.mmdb");
        TestMmdb.Write(path, new Dictionary<string, string>
        {
            ["203.0.113.0/24"] = "DE",
            ["198.51.100.0/24"] = "US",
            ["192.0.2.0/24"] = "CN",
            ["8.8.8.0/24"] = "US",
        });
        return path;
    }
}

public class RegionGuardTests : IDisposable
{
    private readonly TestEnvironment _env = new();
    private readonly string _db;

    public RegionGuardTests()
    {
        _db = Countries.Write(_env.DataDirectory);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(GeoIpService.PathVariable, null);
        _env.Dispose();
    }

    private GeoIpService Geo(string? path)
    {
        Environment.SetEnvironmentVariable(GeoIpService.PathVariable, path);
        try { return new GeoIpService(_env.Paths, new StubHttpClientFactory(StubHandler.Text(""))); }
        finally { Environment.SetEnvironmentVariable(GeoIpService.PathVariable, null); }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.178.20")]
    [InlineData("169.254.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:192.168.1.1")]
    public void Own_networks_are_never_guarded(string address)
        => Assert.True(RegionGuard.IsOwnNetwork(IPAddress.Parse(address)));

    [Theory]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("8.8.8.8")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:203.0.113.10")]
    public void Public_addresses_are(string address)
        => Assert.False(RegionGuard.IsOwnNetwork(IPAddress.Parse(address)));

    [Fact]
    public void The_reader_finds_the_country_of_an_address()
    {
        using var geo = Geo(_db);

        Assert.True(geo.External);
        Assert.Equal("DE", geo.CountryOf(IPAddress.Parse(Countries.German)));
        Assert.Equal("US", geo.CountryOf(IPAddress.Parse("::ffff:" + Countries.American)));
        Assert.Null(geo.CountryOf(IPAddress.Parse(Countries.Unknown)));
        Assert.Null(geo.CountryOf(IPAddress.Parse("2001:db8::1"))); // an IPv4 database knows no IPv6
        Assert.Equal("Test-Country", geo.DatabaseType);
        Assert.False(geo.IsDue(DateTime.UtcNow)); // a file of one's own is never downloaded
    }

    [Fact]
    public void Allow_lets_in_only_the_listed_countries_and_Block_all_but_them()
    {
        using var geo = Geo(_db);
        var guard = new RegionGuard(_env.Config, geo);
        var allow = new RegionBlockSettings { Enabled = true, Mode = RegionMode.Allow, Countries = ["DE", "AT"] };
        var block = new RegionBlockSettings { Enabled = true, Mode = RegionMode.Block, Countries = ["CN"] };

        Assert.True(guard.Check(IPAddress.Parse(Countries.German), allow).Allowed);
        Assert.Equal(new RegionVerdict(false, "US", "country not allowed"), guard.Check(IPAddress.Parse(Countries.American), allow));
        Assert.False(guard.Check(IPAddress.Parse(Countries.Unknown), allow).Allowed); // unknown is not on an allow list
        Assert.True(guard.Check(IPAddress.Parse("192.168.1.2"), allow).Allowed);

        Assert.False(guard.Check(IPAddress.Parse(Countries.Chinese), block).Allowed);
        Assert.True(guard.Check(IPAddress.Parse(Countries.American), block).Allowed);
        Assert.True(guard.Check(IPAddress.Parse(Countries.Unknown), block).Allowed);
    }

    [Fact]
    public void Without_a_database_a_public_address_is_refused_and_the_LAN_is_not()
    {
        using var geo = Geo(Path.Combine(_env.DataDirectory, "missing.mmdb"));
        var guard = new RegionGuard(_env.Config, geo);
        var settings = new RegionBlockSettings { Enabled = true, Mode = RegionMode.Block, Countries = ["CN"] };

        var verdict = guard.Check(IPAddress.Parse(Countries.American), settings);
        Assert.False(verdict.Allowed);
        Assert.StartsWith("no country database", verdict.Reason);
        Assert.True(guard.Check(IPAddress.Parse("10.0.0.5"), settings).Allowed);
    }

    [Fact]
    public void A_broken_file_counts_as_no_database()
    {
        var broken = Path.Combine(_env.DataDirectory, "broken.mmdb");
        File.WriteAllText(broken, "not a database");
        using var geo = Geo(broken);

        Assert.False(geo.IsAvailable);
        Assert.Contains("cannot be read", geo.Error);
        Assert.Throws<InvalidOperationException>(() => geo.CountryOf(IPAddress.Parse(Countries.German)));
    }

    [Fact]
    public void The_downloaded_database_is_due_when_missing_or_from_an_earlier_month()
    {
        using var geo = Geo(null);

        Assert.False(geo.External);
        Assert.EndsWith(Path.Combine("geoip", "dbip-country-lite.mmdb"), geo.FilePath);
        Assert.True(geo.IsDue(new DateTime(2026, 11, 30)));
    }

    [Theory]
    [InlineData("de, at ch", new[] { "DE", "AT", "CH" }, new string[0])]
    [InlineData("DE;DE\nfr", new[] { "DE", "FR" }, new string[0])]
    [InlineData("Germany, D, DE", new[] { "DE" }, new[] { "Germany", "D" })]
    [InlineData("", new string[0], new string[0])]
    public void Country_codes_are_read_from_a_text(string text, string[] codes, string[] wrong)
    {
        Assert.Equal(codes, RegionGuard.ParseCountries(text, out var bad));
        Assert.Equal(wrong, bad);
    }

    [Fact]
    public void The_scopes_follow_the_paths()
    {
        Assert.Equal(RegionScope.Updates, RegionGuard.ScopeOf("/nic/update"));
        Assert.Equal(RegionScope.Updates, RegionGuard.ScopeOf("/api/update"));
        Assert.Equal(RegionScope.Updates, RegionGuard.ScopeOf("/update"));
        Assert.Equal(RegionScope.Updates, RegionGuard.ScopeOf("/api/source"));
        Assert.Equal(RegionScope.Apis, RegionGuard.ScopeOf("/api/v1/status"));
        Assert.Equal(RegionScope.Apis, RegionGuard.ScopeOf("/api/health"));
        Assert.Equal(RegionScope.Apis, RegionGuard.ScopeOf("/healthz"));
        Assert.Equal(RegionScope.Pages, RegionGuard.ScopeOf("/Login"));
        Assert.Equal(RegionScope.Pages, RegionGuard.ScopeOf("/matui/matui.css"));
        Assert.Equal(RegionScope.Pages, RegionGuard.ScopeOf("/updates")); // not the receiver
    }

    [Fact]
    public void The_settings_check_the_codes_the_scope_and_that_nobody_shuts_themselves_out()
    {
        using var geo = Geo(_db);
        var guard = new RegionGuard(_env.Config, geo);
        var settings = new SettingsService(_env.Config, _env.Log);
        var german = IPAddress.Parse(Countries.German);

        Assert.Contains("countries", settings.ChangeRegionBlock(new(true, RegionMode.Allow, "Germany", true, false, false), "admin", german, guard.Check).Keys);
        Assert.Contains("countries", settings.ChangeRegionBlock(new(true, RegionMode.Allow, "", true, false, false), "admin", german, guard.Check).Keys);
        Assert.Contains("scope", settings.ChangeRegionBlock(new(true, RegionMode.Allow, "DE", false, false, false), "admin", german, guard.Check).Keys);
        Assert.Contains("self", settings.ChangeRegionBlock(new(true, RegionMode.Allow, "AT", true, true, false), "admin", german, guard.Check).Keys);
        Assert.False(_env.Config.Current.Settings.RegionBlock.Enabled); // nothing was saved

        Assert.Empty(settings.ChangeRegionBlock(new(true, RegionMode.Allow, "de at", true, true, false), "admin", german, guard.Check));
        var saved = _env.Config.Current.Settings.RegionBlock;
        Assert.True(saved.Enabled);
        Assert.Equal(["DE", "AT"], saved.Countries);
        Assert.True(saved.Pages);
        // from the LAN the pages may be guarded with any list
        Assert.Empty(settings.ChangeRegionBlock(new(true, RegionMode.Allow, "AT", true, true, false), "admin", IPAddress.Parse("192.168.1.5"), guard.Check));
        Assert.Contains(_env.Log.Recent(5), e => e.Message.Contains("region block changed by admin: only AT"));
    }
}

/// <summary>Matddns with the test country database in MATDDNS_GEOIP_DB.</summary>
public sealed class RegionFactory : MatddnsFactory
{
    public RegionFactory()
        : base(platformKey: true, engineKey: true, authority: null, geoIpDb: Countries.Write(Directory.CreateTempSubdirectory("matddns-geo-").FullName))
    {
    }
}

public sealed class RegionBlockSiteTests(RegionFactory site) : IClassFixture<RegionFactory>
{
    private HttpClient From(string address)
    {
        var client = site.Anonymous();
        client.DefaultRequestHeaders.Add(MatddnsFactory.RemoteAddressHeader, address);
        return client;
    }

    private void Block(Action<RegionBlockSettings> change)
    {
        var settings = new RegionBlockSettings { Enabled = true, Mode = RegionMode.Allow, Countries = ["DE"] };
        change(settings);
        site.Configure(c => c.Settings.RegionBlock = settings);
    }

    [Fact]
    public async Task A_DynDNS_push_from_a_country_that_is_not_allowed_is_refused_before_the_token_is_looked_at()
    {
        Block(s => s.Updates = true);
        try
        {
            var refused = await From(Countries.American).GetAsync("/nic/update?token=whatever&ipv4=198.51.100.1");
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(RegionBlock.RefusedText, await refused.Content.ReadAsStringAsync());

            // from Germany and from the LAN the receiver answers as always (here: a wrong token)
            Assert.Equal("badauth", await (await From(Countries.German).GetAsync("/nic/update?token=whatever")).Content.ReadAsStringAsync());
            Assert.Equal("badauth", await (await From("192.168.1.20").GetAsync("/nic/update?token=whatever")).Content.ReadAsStringAsync());

            // the pages and the APIs are not guarded in this setting
            Assert.Equal(HttpStatusCode.OK, (await From(Countries.American).GetAsync("/Login?local=1")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await From(Countries.American).GetAsync("/api/health")).StatusCode);

            var (total, top) = site.Services.GetRequiredService<RegionGuard>().Blocked();
            Assert.True(total >= 1);
            Assert.Contains(top, t => t.Country == "US");
        }
        finally { site.Configure(c => c.Settings.RegionBlock = new RegionBlockSettings()); }
    }

    [Fact]
    public async Task Pages_and_APIs_are_guarded_when_chosen()
    {
        Block(s => { s.Updates = false; s.Pages = true; s.Apis = true; });
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await From(Countries.Chinese).GetAsync("/Login?local=1")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await From(Countries.Chinese).GetAsync("/matui/matui.css")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await From(Countries.Chinese).GetAsync("/api/health")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await From(Countries.German).GetAsync("/Login?local=1")).StatusCode);
            // the Docker health check comes from the container itself
            Assert.Equal(HttpStatusCode.OK, (await From("127.0.0.1").GetAsync("/api/health")).StatusCode);
            // the receiver is not guarded in this setting
            Assert.Equal("badauth", await (await From(Countries.Chinese).GetAsync("/nic/update?token=whatever")).Content.ReadAsStringAsync());
        }
        finally { site.Configure(c => c.Settings.RegionBlock = new RegionBlockSettings()); }
    }

    [Fact]
    public async Task Off_nothing_is_guarded()
    {
        site.Configure(c => c.Settings.RegionBlock = new RegionBlockSettings { Enabled = false, Countries = ["DE"], Pages = true, Apis = true });
        Assert.Equal(HttpStatusCode.OK, (await From(Countries.Chinese).GetAsync("/Login?local=1")).StatusCode);
        Assert.Equal("badauth", await (await From(Countries.Chinese).GetAsync("/nic/update?token=whatever")).Content.ReadAsStringAsync());
    }
}
