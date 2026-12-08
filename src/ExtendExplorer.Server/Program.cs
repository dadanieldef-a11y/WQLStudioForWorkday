using System.Diagnostics;
using System.Text.Json;
using ExtendExplorer.Server.Services;

var builder = WebApplication.CreateBuilder(args);

// ── Local desktop hosting ───────────────────────────────────────────────────
// The published, self-contained exe should behave like a double-click desktop
// app, so bind a fixed http port on localhost. Port 3000 is mandatory here, not
// just convenient: the Workday OAuth client's registered redirect URI is
// http://wqlstudio.localhost:3000/api/auth/callback (see publicHost below),
// and OAuth only returns to that exact
// URL. launchSettings.json pins this during development but is NOT used by a
// published exe, so it must be set here for the packaged build. An explicit
// ASPNETCORE_URLS (or --urls) still wins.
var configuredUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
var launchUrl = string.IsNullOrWhiteSpace(configuredUrls)
    ? "http://localhost:3000"
    : configuredUrls.Split(';', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
if (string.IsNullOrWhiteSpace(configuredUrls))
    builder.WebHost.UseUrls(launchUrl);

// ── Public host name for the browser + OAuth redirect URI ───────────────────
// Workday's edge firewall (auth.api.workday.com) returns an HTML 403 for any
// token request whose body contains a localhost / 127.0.0.1 URL, so a
// redirect_uri of http://localhost:3000/... can never complete the code
// exchange. The firewall matches the bare host only, so a subdomain of
// localhost gets through: browsers resolve *.localhost to loopback themselves
// (no DNS, no hosts file) and treat it as a secure context even over http, so
// File System Access (Save As / streaming export) keeps working. Kestrel still
// listens only on loopback. The API client must register
// http://wqlstudio.localhost:3000/api/auth/callback.
// WQLSTUDIO_HOST overrides the name; set it to "localhost" to opt out.
var publicHost = (Environment.GetEnvironmentVariable("WQLSTUDIO_HOST") ?? "").Trim();
if (publicHost.Length == 0) publicHost = "wqlstudio.localhost";

// ── JSON: camelCase over the wire, matching the client + the Monaco JS ──────
builder.Services
    .AddControllers()
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.JsonSerializerOptions.DefaultIgnoreCondition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });

// ── Server-side session holds the Workday access token ──────────────────────
// This is the C# analogue of the original's iron-session cookie: the token
// lives on the server; the cookie carries only an opaque session id. The
// browser (and the WASM client) never see the token — it's attached as the
// Bearer only by the API controllers. SameSite=Lax lets the cookie ride the
// OAuth redirect back from Workday.
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.Name = "wd_explorer_session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.IsEssential = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.IdleTimeout = TimeSpan.FromHours(8);
});
builder.Services.AddHttpContextAccessor();

// Named HttpClient for all Workday/WCP calls. We surface upstream status codes
// ourselves (including 401), so auto-redirect is off.
builder.Services.AddHttpClient(WorkdayClient.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(100);
    // .NET's HttpClient sends no User-Agent by default, and Workday's edge
    // firewall blocks requests without one (an HTML "Your request has been
    // blocked" 403 on the token call, even with valid credentials). Identify
    // the app on every Workday call, token exchange included.
    var version = typeof(WorkdayClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    c.DefaultRequestHeaders.UserAgent.TryParseAdd($"WQLStudio/{version}");
    c.DefaultRequestHeaders.UserAgent.TryParseAdd($"(.NET {Environment.Version})");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
});

builder.Services.AddScoped<WorkdaySessionStore>();
builder.Services.AddScoped<OAuthService>();
builder.Services.AddScoped<WorkdayClient>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}

// Anything reached on a loopback literal (old bookmarks, the dev launch
// profile) is bounced to the public host. This matters beyond the redirect
// URI: the session cookie is per host, so login must start on the same host
// the OAuth callback returns to, or the callback fails with state_mismatch.
// http only: the dev https profile's certificate covers localhost alone.
app.Use(async (ctx, next) =>
{
    var host = ctx.Request.Host.Host;
    var isLoopbackLiteral =
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host == "127.0.0.1" || host == "[::1]" || host == "::1";
    if (isLoopbackLiteral &&
        ctx.Request.Scheme == "http" &&
        !host.Equals(publicHost, StringComparison.OrdinalIgnoreCase))
    {
        var target = new HostString(publicHost, ctx.Request.Host.Port ?? 80);
        ctx.Response.Redirect(
            $"http://{target}{ctx.Request.PathBase}{ctx.Request.Path}{ctx.Request.QueryString}");
        return;
    }
    await next();
});

// Serve the Blazor WebAssembly client's framework files + static assets.
app.UseBlazorFrameworkFiles();
// Our own static assets (js/css/html and the guide) aren't renamed per build the
// way Blazor's framework files are, so a browser that cached an older copy
// would mix it with a newer app and fail (e.g. "Could not find
// 'appInterop.exportOpen'"). Ask the browser to revalidate them on every load,
// in the published exe as well as in development. The cost is one cheap
// "not modified" check per file on a local server. Files under _framework/
// (served above) keep their own long-lived, content-hashed caching.
app.UseStaticFiles(new Microsoft.AspNetCore.Builder.StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-cache";
    },
});

app.UseRouting();
app.UseSession();

app.MapControllers();
// Any non-/api route falls through to the SPA shell so client-side routing +
// the post-login redirect to "/" both boot the WASM app.
app.MapFallbackToFile("index.html");

// Once Kestrel is actually listening, pop the tool open in the default browser
// so launching the exe just opens the app. Set WD_EXPLORER_NO_BROWSER=1 to
// suppress (headless / server use). Kestrel also prints the URL to the console,
// so manual open still works if this can't.
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (Environment.GetEnvironmentVariable("WD_EXPLORER_NO_BROWSER") == "1") return;
    try
    {
        var open = launchUrl
            .Replace("0.0.0.0", "localhost")
            .Replace("[::]", "localhost")
            .Replace("+", "localhost");
        // Open on the public host so login starts where the callback lands.
        if (Uri.TryCreate(open, UriKind.Absolute, out var openUri) &&
            openUri.IsLoopback && openUri.Scheme == Uri.UriSchemeHttp)
        {
            open = new UriBuilder(openUri) { Host = publicHost }.Uri.GetLeftPart(UriPartial.Authority);
        }
        Process.Start(new ProcessStartInfo(open) { UseShellExecute = true });
    }
    catch
    {
        // No default browser / headless — ignore; the console shows the URL.
    }
});

app.Run();
