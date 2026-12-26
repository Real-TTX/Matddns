using System.Threading.RateLimiting;
using Matddns.Api;
using Matddns.Platform;
using Matddns.Services;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

// The UI and the log are English: system messages (a refused connection, a timeout) must not follow the language of the host.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

// Request URLs carry secrets in their query strings (?token=, DynDNS update URLs with {password}), so neither the
// inbound request log nor HttpClientFactory's outbound request log may record them at Information level.
builder.Logging.AddFilter("Microsoft.AspNetCore", Microsoft.Extensions.Logging.LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", Microsoft.Extensions.Logging.LogLevel.Warning);

var dataDir = Environment.GetEnvironmentVariable("MATDDNS_DATA") ?? "/data";
Directory.CreateDirectory(dataDir);
var keysDir = Path.Combine(dataDir, "keys");
Directory.CreateDirectory(keysDir);

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    .SetApplicationName("Matddns");

builder.Services.AddRazorPages();
builder.Services.AddHttpClient();

builder.Services.AddSingleton(new PathOptions(dataDir));
builder.Services.AddSingleton<ConfigService>();
builder.Services.AddSingleton<LiveFeed>();
builder.Services.AddSingleton<LogService>();
builder.Services.AddSingleton<HistoryService>();
builder.Services.AddSingleton<SourceAttempts>();
// The region block: the country database (DB-IP Lite, downloaded while the block is on) and the guard in front of everything.
builder.Services.AddSingleton<GeoIpService>();
builder.Services.AddSingleton<RegionGuard>();
builder.Services.AddHostedService<GeoIpUpdater>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<PublicIpClient>();
builder.Services.AddSingleton<DnsLookupClient>();
builder.Services.AddSingleton<FritzboxClient>();
builder.Services.AddSingleton<UnifiClient>();
builder.Services.AddSingleton<UnifiCloudClient>();
builder.Services.AddSingleton<NetcupClient>();
builder.Services.AddSingleton<NetcupCloudClient>();
builder.Services.AddSingleton<CloudflareClient>();
builder.Services.AddSingleton<HetznerClient>();
builder.Services.AddSingleton<GoDaddyClient>();
builder.Services.AddSingleton<MatddnsClient>();
builder.Services.AddSingleton<DynDnsClient>();
builder.Services.AddSingleton<RecordWriter>();
builder.Services.AddSingleton<SourceResolver>();
builder.Services.AddSingleton<ReachabilityChecker>();
builder.Services.AddSingleton<StatusService>();
builder.Services.AddSingleton<TimeZoneService>();
builder.Services.AddSingleton<Matddns.Support.Toolkit>();
builder.Services.AddSingleton<PushReceiver>();
builder.Services.AddSingleton<UpdaterService>(); // also injected by the management API (POST /api/v1/run)
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdaterService>());
// Mail through MatSMTP when Mattiverse provides it (MATSMTP_*, MatDesign docs/PLATFORM.md): all mail goes there and the SMTP server settings are fixed.
var smtp = MatSmtpSettings.From(builder.Configuration);
builder.Services.AddSingleton(smtp);
builder.Services.AddSingleton<IMailSender, MailKitSender>();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<UserService>();
// Wrong keys on /api/v1 and the key part of /api: 429 after 10 per minute and address (a valid key is never limited).
builder.Services.AddSingleton(new KeyFailureLimiter());

// The Mat platform contract (MatDesign docs/PLATFORM.md): /api, /api/health, /api/state, /api/configure, /api/actions/{id}.
// Its key is MAT_API_KEY; without it the engine key (MATDDNS_API_KEY, config Matddns:ApiKey) opens /api too, so a caller that has
// only the engine key (an install from an older Mattiverse catalog) needs no second one. The engine API itself only takes the engine key.
if (string.IsNullOrWhiteSpace(builder.Configuration[MatPlatformSettings.ApiKeyVariable]))
{
    var engineKey = Environment.GetEnvironmentVariable("MATDDNS_API_KEY");
    if (string.IsNullOrWhiteSpace(engineKey)) engineKey = builder.Configuration["Matddns:ApiKey"];
    if (!string.IsNullOrWhiteSpace(engineKey)) builder.Configuration[MatPlatformSettings.ApiKeyVariable] = engineKey.Trim();
}
// The anonymous /api and /api/health keep the limit of the other monitoring endpoints (60 requests per minute and address).
var platform = builder.AddMatPlatform<MatddnsPlatform>(o => MatddnsPlatform.Describe(o, smtp), o =>
{
    o.AnonymousPermitPerMinute = 60;
    // The Connections area (System -> Connections): Matddns has no roles, every account is an administrator. What it uses (MatIdentity, MatSMTP)
    // comes from variables only, so no DataDirectory: nothing is entered by hand and MatPlatform keeps no file of its own.
    o.ConnectionsAccess = http => Task.FromResult(http.User.Identity?.IsAuthenticated == true);
    o.UiLanguage = _ => "en";
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(opt =>
    {
        opt.Cookie.Name = "matddns.auth";
        opt.Cookie.HttpOnly = true;
        opt.Cookie.SameSite = SameSiteMode.Lax;
        opt.LoginPath = "/Login";
        opt.LogoutPath = "/Logout";
        opt.ExpireTimeSpan = TimeSpan.FromDays(30);
        opt.SlidingExpiration = true;
        // End a session as soon as its account is deleted, its password changed or MatIdentity signed it out (the cookie itself stays valid for 30 days).
        opt.Events.OnValidatePrincipal = MatddnsSession.ValidateAsync;
    })
    // Sign-in through MatIdentity, only with MATIDENTITY_AUTHORITY (nothing changes without it); the local form stays at /Login?local=1.
    .AddMatIdentitySignIn<MatddnsIdentityUsers>(platform, o =>
    {
        o.CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.LoginPath = "/Login";
        o.AccessDeniedPath = "/Login?local=1&denied=1";
    });

builder.Services.AddAuthorization(opt =>
{
    opt.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

builder.Services.Configure<Microsoft.AspNetCore.Mvc.RazorPages.RazorPagesOptions>(opt =>
{
    opt.Conventions.AllowAnonymousToPage("/Login");
    opt.Conventions.AllowAnonymousToPage("/StatusCode"); // says nothing but the status
    // throttle the login page per client IP so credentials can't be brute-forced
    opt.Conventions.AddPageApplicationModelConvention("/Login",
        m => m.EndpointMetadata.Add(new EnableRateLimitingAttribute("login")));
});

// Rate limiting: protect the anonymous surface (token-guarded DynDNS/peer endpoints, monitoring API) from brute force / floods.
// Partitioned per client IPv4 address or IPv6 /64 (ClientAddress). Behind a reverse proxy, configure ForwardedHeaders so this sees the real IP.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientAddress.KeyOf(ctx),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(5) }));
    options.AddPolicy("api", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientAddress.KeyOf(ctx),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
    // The anonymous monitoring state (GET /api/state without a key or token) is answered by a middleware, not by an endpoint, so an endpoint
    // policy never sees it: it gets the same limit as the "api" policy here. Everything else passes this limiter untouched.
    // A sign-in costs 600,000 rounds of PBKDF2: at most two are checked at the same time (the rest wait in a queue), so many addresses together cannot
    // keep the CPU busy with them.
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            MonitoringCompatibility.IsAnonymousState(ctx.Request)
                ? RateLimitPartition.GetFixedWindowLimiter(
                    "state:" + ClientAddress.KeyOf(ctx),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetNoLimiter(string.Empty)),
        PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Path.Equals("/Login", StringComparison.OrdinalIgnoreCase)
                ? RateLimitPartition.GetConcurrencyLimiter("password-checks",
                    _ => new ConcurrencyLimiterOptions { PermitLimit = 2, QueueLimit = 64, QueueProcessingOrder = QueueProcessingOrder.OldestFirst })
                : RateLimitPartition.GetNoLimiter(string.Empty)));
});

var app = builder.Build();

// Behind a TLS-terminating reverse proxy, honor X-Forwarded-Proto/For so the request scheme becomes https
// (making the auth cookie Secure via SameAsRequest) and the client IP is the real one (for rate limiting).
// Opt-in only: without a trusted proxy a client could spoof these headers.
if (Environment.GetEnvironmentVariable("MATDDNS_FORWARDED_HEADERS")?.Trim().ToLowerInvariant() is "1" or "true" or "yes")
{
    var fho = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
    fho.KnownIPNetworks.Clear(); // trust the proxy in front of us (typical container/reverse-proxy setup)
    fho.KnownProxies.Clear();
    app.UseForwardedHeaders(fho);
}

// The region block decides on the caller's address before anything else of Matddns answers (System -> Region block).
app.UseRegionBlock();

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers.XFrameOptions = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

// A person who opens an address that does not exist gets a page (StatusCode.cshtml); everything a machine calls keeps its empty answer.
app.UseStatusCodePagesWithReExecute("/StatusCode/{0}");
app.Use((ctx, next) =>
{
    var person = HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
        && !new[] { "/api", "/healthz", "/live", "/nic", "/update" }.Any(p => ctx.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));
    if (!person && ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } pages) pages.Enabled = false;
    return next();
});

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // The service worker, manifest and offline page must never be served from a stale HTTP cache; assets that carry
        // their build tag (?v=) can be cached for good.
        var file = ctx.File.Name;
        ctx.Context.Response.Headers.CacheControl =
            file is "sw.js" or "manifest.webmanifest" or "offline.html" ? "no-cache"
            : ctx.Context.Request.Query.ContainsKey("v") ? "public, max-age=31536000, immutable"
            : "public, max-age=3600";
    }
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseKeyFailureLimit();
// An anonymous GET /api/state is a monitor: it gets the old monitoring state (see MonitoringCompatibility).
app.UseMonitoringState();
app.MapRazorPages();

// Liveness + public monitoring endpoints (no authentication, for monitoring software).
app.MapGet("/healthz", () => "ok").AllowAnonymous();

// The live feed of the signed-in pages (server-sent events): "state" when something changed (the dashboard reads itself again) and, with ?log=1,
// every new log entry (the Log page). Off (System -> Log: Live log) it answers 204, which tells the browser not to try again.
app.MapGet("/live", async (HttpContext ctx, LiveFeed feed, ConfigService config, TimeZoneService times, IHostApplicationLifetime lifetime) =>
{
    using var subscription = feed.Subscribe(log: ctx.Request.Query["log"] == "1");
    if (subscription == null)
    {
        ctx.Response.StatusCode = feed.Enabled ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status204NoContent;
        return;
    }

    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache, no-store";
    ctx.Response.Headers["X-Accel-Buffering"] = "no"; // no buffering in a reverse proxy
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
    // A stream ends after ten minutes and the browser opens a new one: the sign-in is checked again, so a session that was ended does not keep listening.
    stop.CancelAfter(TimeSpan.FromMinutes(10));
    var ct = stop.Token;
    var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
    try
    {
        // the headers at once, so the page knows it is connected; "retry" is how long the browser waits before it connects again
        await ctx.Response.WriteAsync("retry: 5000\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeat.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                if (!await subscription.Reader.WaitToReadAsync(heartbeat.Token)) break; // the live feed was switched off
                while (subscription.Reader.TryRead(out var e))
                {
                    var data = "{}";
                    if (e.Entry is { } entry)
                    {
                        // the entry, and what the Log page shows of it (the server knows the time zone and the page of the sender)
                        var line = Matddns.Support.LogLine.Of(entry, config.Current);
                        data = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            time = entry.Timestamp, level = entry.Level.ToString(), source = entry.Source, message = entry.Message,
                            shown = times.Format(entry.Timestamp), sender = line.Sender, href = line.Href, text = line.Message
                        }, json);
                    }
                    await ctx.Response.WriteAsync($"event: {e.Kind}\ndata: {data}\n\n", ct);
                }
                await ctx.Response.Body.FlushAsync(ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // a comment now and then keeps the connection open through proxies and finds a page that is gone
                await ctx.Response.WriteAsync(": keep-alive\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
    }
    catch (OperationCanceledException) { /* the page went away or Matddns stops */ }
    catch (IOException) { /* the connection broke */ }
}).RequireAuthorization();

// The platform contract (/api, /api/state with a key or token, /api/configure, /api/actions/{id}) and its /api/health, which also
// carries the old monitoring fields (sources, rules, ipChanges): one answer for the monitors and the platform.
app.MapMatPlatform();
app.MapMonitoringHealth();

// Peer pull: another Matddns instance reads this instance's source entries (IPs only, no secrets),
// authenticated by any DynDNS-Server token on this instance.
app.MapGet("/api/source", (HttpContext ctx, ConfigService config, StatusService status) =>
{
    var token = ctx.Request.Query["token"].FirstOrDefault();
    var valid = !string.IsNullOrEmpty(token) &&
                config.Read(c => c.Sources.Any(s => s.Kind == Matddns.Models.SourceKind.Push && s.Push != null && PushReceiver.TokenEquals(s.Push.Token, token)));
    if (!valid)
        return Results.Json(new { status = "unauthorized", message = "Invalid or missing token." }, statusCode: 401);
    var s = status.Build(0);
    return Results.Json(new { time = s.Time, sources = s.SourceList });
}).AllowAnonymous().RequireRateLimiting("api");

// DynDNS receiver: external devices push their IP into a "Push" source (token-protected).
// JSON API form: /api/update?token=<token>&ipv4=<v4>&ipv6=<v6>  (send either or both; legacy ?ip= auto-detects family).
app.MapGet("/api/update", async (HttpContext ctx, PushReceiver push) =>
{
    var q = ctx.Request.Query;
    var token = q["token"].FirstOrDefault();
    var hostname = q["hostname"].FirstOrDefault();
    var ipv4 = q["ipv4"].FirstOrDefault();
    var ipv6 = q["ipv6"].FirstOrDefault();
    var ipAuto = q["ip"].FirstOrDefault();
    var caller = ctx.Connection.RemoteIpAddress?.ToString();
    var r = await push.UpdateAsync(token, hostname, ipv4, ipv6, ipAuto, caller, app.Lifetime.ApplicationStopping); // a router that hangs up does not cancel a write
    return r.Status switch
    {
        "ok" => Results.Json(new { status = "ok", changed = r.Changed, ipv4 = r.Ipv4, ipv6 = r.Ipv6, time = DateTime.UtcNow }, statusCode: 200),
        "no-ip" => Results.Json(new { status = "no-ip", message = "Supply ipv4 and/or ipv6 (or ip)." }, statusCode: 400),
        "no-host" => Results.Json(new { status = "no-host", message = r.Message ?? "Hostname not allowed for this token." }, statusCode: 403),
        "error" => Results.Json(new { status = "error", message = r.Message ?? "Update failed." }, statusCode: 502),
        _ => Results.Json(new { status = "unauthorized", message = "Invalid or missing token." }, statusCode: 401),
    };
}).AllowAnonymous().RequireRateLimiting("api");

// dyndns2-compatible (routers / FRITZ!Box / UniFi): /nic/update and the shorter /update alias.
// Token via HTTP Basic auth password or ?token= (literal, or a client placeholder like %p); ipv4/ipv6 (or myip) set the address(es).
// A dynamic receiver also reads ?hostname= and writes that record. Keeps the dyndns2 plain-text protocol these clients expect.
async Task<IResult> DynDns2Update(HttpContext ctx, PushReceiver push)
{
    var q = ctx.Request.Query;
    var token = PushReceiver.BasicAuthPassword(ctx.Request.Headers.Authorization.FirstOrDefault())
                ?? q["token"].FirstOrDefault();
    var hostname = q["hostname"].FirstOrDefault();
    // ipv4/ipv6 are canonical; myip/myipv6 accepted silently for stock dyndns2 clients.
    var ipv4 = q["ipv4"].FirstOrDefault() ?? q["myip"].FirstOrDefault();
    var ipv6 = q["ipv6"].FirstOrDefault() ?? q["myipv6"].FirstOrDefault() ?? q["myip6"].FirstOrDefault();
    var ipAuto = q["ip"].FirstOrDefault();
    var caller = ctx.Connection.RemoteIpAddress?.ToString();
    var r = await push.UpdateAsync(token, hostname, ipv4, ipv6, ipAuto, caller, app.Lifetime.ApplicationStopping); // a router that hangs up does not cancel a write
    var body = r.Status switch
    {
        "unauthorized" => "badauth",
        "no-ip" => "nohost",
        "no-host" => "nohost",
        "error" => "dnserr",
        _ => $"{(r.Changed ? "good" : "nochg")} {string.Join(" ", new[] { r.Ipv4, r.Ipv6 }.Where(x => x != null))}".Trim(),
    };
    return Results.Text(body, "text/plain", statusCode: 200); // dyndns2 carries status in the body
}
app.MapGet("/nic/update", DynDns2Update).AllowAnonymous().RequireRateLimiting("api");
app.MapGet("/update", DynDns2Update).AllowAnonymous().RequireRateLimiting("api");

// Management API for Mattiverse (/api/v1): guarded by the X-Api-Key header (MATDDNS_API_KEY), not by the cookie login.
app.MapManagementApi();

app.Services.GetRequiredService<ConfigService>().EnsureLoaded();
// the live feed listens to the changes of the configuration from the start
app.Services.GetRequiredService<LiveFeed>();
// An install from before the history of IP changes: take the updates of the log over once.
app.Services.GetRequiredService<HistoryService>().SeedFrom(
    app.Services.GetRequiredService<LogService>().EntriesOfLevel(Matddns.Services.LogLevel.Update, HistoryService.MaxEntries).Reverse());

app.Run();

public partial class Program; // makes the entry point visible to WebApplicationFactory in the integration tests

public record PathOptions(string DataDir)
{
    public string ConfigFile => Path.Combine(DataDir, "config.json");
    public string LogFile => Path.Combine(DataDir, "log.txt");
}
