using System.Net;
using System.Text.RegularExpressions;
using Matddns.Models;
using Matddns.Services;
using Matddns.Api;
using Microsoft.AspNetCore.Builder;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Matddns.Tests;

/// <summary>
/// The whole app in memory, on its own empty data directory, without the background updater. <see cref="PlatformKey"/> is <c>MAT_API_KEY</c> and
/// <see cref="EngineKey"/> is <c>MATDDNS_API_KEY</c> (each only when asked for); with an <c>authority</c> the sign-in through MatIdentity is on, with a
/// fixed OpenID configuration so that no MatIdentity has to run (the tests only look at the redirects). Program reads its settings from environment
/// variables, so the test classes run one after the other (DisableTestParallelization). The administrator is <c>admin</c> / <c>admin</c>.
/// </summary>
public class MatddnsFactory : WebApplicationFactory<Program>
{
    public const string PlatformKey = "platform-key-0123456789";
    public const string EngineKey = "engine-key-9876543210";
    public const string SessionCookie = "matddns.auth";

    /// <summary>The key MatIdentity signs with in the tests (made here, no network): it is in the keys of the fixed OpenID configuration (logout tokens).</summary>
    public static readonly SigningCredentials Credentials = new(new RsaSecurityKey(System.Security.Cryptography.RSA.Create(2048)) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256);

    private readonly string _data = Path.Combine(Path.GetTempPath(), "matddns-tests-" + Guid.NewGuid().ToString("N"));
    private readonly bool _platformKey;
    private readonly bool _engineKey;
    private readonly string? _authority;
    private readonly bool _reachable;
    private readonly IReadOnlyDictionary<string, string>? _smtp;
    private readonly bool _keyLimit;
    private readonly string? _geoIpDb;

    /// <summary>The header a test sets to be called from that address (the region block decides by it); without it the request has no address.</summary>
    public const string RemoteAddressHeader = "X-Test-Remote-Address";

    public MatddnsFactory()
        : this(platformKey: true, engineKey: true, authority: null)
    {
    }

    protected MatddnsFactory(bool platformKey, bool engineKey, string? authority, bool reachable = true, IReadOnlyDictionary<string, string>? smtp = null, bool keyLimit = false, string? geoIpDb = null)
    {
        _keyLimit = keyLimit;
        _geoIpDb = geoIpDb;
        _smtp = smtp;
        _platformKey = platformKey;
        _engineKey = engineKey;
        _authority = authority;
        _reachable = reachable;
        Directory.CreateDirectory(_data);
        SetEnvironment();
    }

    public string DataDirectory => _data;

    private void SetEnvironment()
    {
        Environment.SetEnvironmentVariable("MATDDNS_DATA", _data);
        Environment.SetEnvironmentVariable("MATDDNS_ADMIN_PASSWORD", null);
        Environment.SetEnvironmentVariable("MATDDNS_API_KEY", _engineKey ? EngineKey : null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ApiKeyVariable, _platformKey ? PlatformKey : null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.AuthorityVariable, _authority);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ClientIdVariable, null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ClientSecretVariable, _authority is null ? null : "test-secret");
        Environment.SetEnvironmentVariable(MatPlatformSettings.InternalUrlVariable, null);
        Environment.SetEnvironmentVariable(MatFrameAncestors.Variable, null); // FramedMatddnsFactory sets it through UseSetting
        Environment.SetEnvironmentVariable(GeoIpService.PathVariable, _geoIpDb);
        foreach (var variable in SmtpVariables) Environment.SetEnvironmentVariable(variable, _smtp?.GetValueOrDefault(variable));
    }

    /// <summary>The six <c>MATSMTP_*</c> variables (mail through MatSMTP); set only by <see cref="MatSmtpFactory"/>.</summary>
    public static readonly string[] SmtpVariables =
    [
        MatSmtpSettings.HostVariable, MatSmtpSettings.PortVariable, MatSmtpSettings.UsernameVariable,
        MatSmtpSettings.PasswordVariable, MatSmtpSettings.FromVariable, MatSmtpSettings.TlsVariable,
    ];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Program reads these before the host is built; set them again in case another factory changed them meanwhile.
        SetEnvironment();

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.AddSingleton<IStartupFilter, RemoteAddressFromHeader>();
            // The test classes share one address and send wrong keys on purpose: only KeyLimitFactory has the real limit of wrong keys.
            if (!_keyLimit) services.Replace(ServiceDescriptor.Singleton(new KeyFailureLimiter(100_000)));

            if (_authority is not null && _reachable)
            {
                var configuration = new OpenIdConnectConfiguration
                {
                    Issuer = _authority,
                    AuthorizationEndpoint = _authority + "/connect/authorize",
                    TokenEndpoint = _authority + "/connect/token",
                    EndSessionEndpoint = _authority + "/connect/logout",
                };
                configuration.SigningKeys.Add(Credentials.Key);

                services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, options =>
                {
                    options.Configuration = configuration;
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
                services.PostConfigure<JwtBearerOptions>(MatApiAccess.BearerScheme, options =>
                {
                    options.Configuration = configuration;
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            }
        });
    }

    /// <summary>A browser that keeps cookies and does not follow redirects (the tests look at each step).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>A browser that already has <paramref name="cookies"/> (a session a test started).</summary>
    public HttpClient Browser(CookieContainer cookies)
    {
        _ = Server;
        return new HttpClient(new CookieContainerHandler(cookies) { InnerHandler = Server.CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
    }

    /// <summary>A caller without credentials (a monitor).</summary>
    public HttpClient Anonymous() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>A caller with <paramref name="key"/> in <c>X-Api-Key</c> (like Mattiverse).</summary>
    public HttpClient Api(string key = PlatformKey)
    {
        var client = Anonymous();
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }

    /// <summary>Changes the configuration of the app (only in the tests; the web layer asks the services).</summary>
    public void Configure(Action<AppConfig> change) => Services.GetRequiredService<ConfigService>().Mutate(change);

    public T Read<T>(Func<AppConfig, T> read) => Services.GetRequiredService<ConfigService>().Read(read);

    /// <summary>A HttpContext with the services of the app, for <see cref="MatIdentitySignIn.CompleteSignInAsync"/> without a running MatIdentity.</summary>
    public DefaultHttpContext Context(IServiceScope scope)
    {
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    /// <summary>Adds a local account with a password (like the user page).</summary>
    public void AddUser(string username, string password, string? externalSubject = null)
    {
        var hash = Services.GetRequiredService<AuthService>().Hash(password);
        Configure(c => c.Users.Add(new UserAccount { Username = username, PasswordHash = hash, ExternalSubject = externalSubject }));
    }

    public UserAccount? User(string username)
        => Read(c => c.Users.FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase)));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var variable in new[] { "MATDDNS_DATA", "MATDDNS_API_KEY", MatPlatformSettings.ApiKeyVariable, MatPlatformSettings.AuthorityVariable, MatPlatformSettings.ClientSecretVariable }.Concat(SmtpVariables))
            Environment.SetEnvironmentVariable(variable, null);
        try { Directory.Delete(_data, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Only the engine key (an install from an older Mattiverse catalog): it opens the platform API too.</summary>
public sealed class EngineKeyOnlyFactory() : MatddnsFactory(platformKey: false, engineKey: true, authority: null);

/// <summary>No key at all: the protected part of /api answers 401, the engine API 503.</summary>
public sealed class NoKeyFactory() : MatddnsFactory(platformKey: false, engineKey: false, authority: null);

/// <summary>With <c>MATIDENTITY_AUTHORITY</c> (a MatIdentity that does not have to run).</summary>
public class IdentityFactory() : MatddnsFactory(platformKey: true, engineKey: true, authority: Authority)
{
    public const string Authority = "http://identity.test";
}

/// <summary>With <c>MATIDENTITY_AUTHORITY</c> on an address where nobody answers (MatIdentity is down).</summary>
public sealed class UnreachableIdentityFactory() : MatddnsFactory(platformKey: true, engineKey: true, authority: "http://127.0.0.1:9", reachable: false);

/// <summary>Helpers of the sign-in tests.</summary>
internal static partial class SignIn
{
    /// <summary>Posts the local form of <paramref name="page"/> (which <paramref name="browser"/> has just loaded).</summary>
    public static Task<HttpResponseMessage> PostLocalFormAsync(HttpClient browser, string url, string page, string user = "admin", string password = "admin")
        => browser.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(page),
            ["Username"] = user,
            ["Password"] = password,
        }));

    public static string AntiforgeryToken(string html) => TokenRegex().Match(html).Groups[1].Value;

    /// <summary>The sign-in page is a page of the MatUi toolkit: its card, no inline style or script, and only icons of the sprite the app ships.</summary>
    public static void IsMatUiPage(MatddnsFactory site, string html)
    {
        Assert.Contains("class=\"mat-auth__card\"", html);
        Assert.DoesNotMatch(@"<[^>]+\sstyle=", html);
        Assert.DoesNotMatch(@"<script(?![^>]*\ssrc=)[^>]*>", html);
        var icons = site.Services.GetRequiredService<Matddns.Support.Toolkit>().IconNames;
        foreach (Match use in IconUseRegex().Matches(html)) Assert.Contains(use.Groups[1].Value, icons);
    }

    [GeneratedRegex(@"<use href=""#mat-i-([a-z0-9-]+)""")]
    private static partial Regex IconUseRegex();

    public static string Path(HttpResponseMessage response) => response.Headers.Location!.OriginalString.Replace("http://localhost", string.Empty);

    public static IEnumerable<string> SetCookies(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [];

    [GeneratedRegex(@"name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)""")]
    private static partial Regex TokenRegex();
}

/// <summary>Takes the address of the caller from <see cref="MatddnsFactory.RemoteAddressHeader"/>: the in-memory server has none of its own.</summary>
internal sealed class RemoteAddressFromHeader : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (http, inner) =>
        {
            if (IPAddress.TryParse(http.Request.Headers[MatddnsFactory.RemoteAddressHeader].ToString(), out var address))
                http.Connection.RemoteIpAddress = address;
            await inner(http);
        });
        next(app);
    };
}
