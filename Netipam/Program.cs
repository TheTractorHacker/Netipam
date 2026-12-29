using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Netipam.Data;
using Netipam.Api;
using Netipam.Proxmox;
using Netipam.Services;
using Netipam.Unifi;
using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

// --------------------
// Services
// --------------------
builder.Services.AddSingleton<UnifiUpdaterControl>();
builder.Services.AddSingleton<ProxmoxUpdaterControl>();
builder.Services.AddSingleton<AppSettingsService>();
builder.Services.AddSingleton<PingStatusService>();
builder.Services.AddSingleton<NetworkScanService>();
builder.Services.AddHostedService<UnifiOnlineStatusUpdater>();
builder.Services.AddHostedService<ProxmoxHostMappingUpdater>();
builder.Services.AddScoped<DatabaseResetService>();
builder.Services.AddScoped<BackupService>();

// Persist DataProtection keys so auth cookies survive restarts (Docker: mount /data/keys)
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo("/data/keys"))
    .SetApplicationName("Netipam");
builder.Services.AddScoped<ExcelExportService>();

// --------------------
// EF Core - SQLite (default) or PostgreSQL
// Provider: Netipam:Provider = Sqlite | Postgres. If unset, a connection string
// containing "Host=" is treated as PostgreSQL, anything else as SQLite.
// --------------------
var configured = builder.Configuration.GetConnectionString("Default") ?? "Data Source=Netipam.db";
var providerSetting = builder.Configuration["Netipam:Provider"];
var usePostgres = string.IsNullOrWhiteSpace(providerSetting)
    ? configured.Contains("Host=", StringComparison.OrdinalIgnoreCase)
    : string.Equals(providerSetting.Trim(), "Postgres", StringComparison.OrdinalIgnoreCase)
      || string.Equals(providerSetting.Trim(), "PostgreSQL", StringComparison.OrdinalIgnoreCase);

string dbConnectionString;
if (usePostgres)
{
    // Keep DateTime semantics identical to SQLite (stored as-is, no UTC enforcement).
    AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    dbConnectionString = configured;

    // Migrations live in a separate assembly that isn't listed in Netipam.deps.json, so load it explicitly.
    var pgMigrations = Path.Combine(AppContext.BaseDirectory, "Netipam.Postgres.dll");
    if (File.Exists(pgMigrations))
        System.Reflection.Assembly.LoadFrom(pgMigrations);
}
else
{
    const string prefix = "Data Source=";
    if (configured.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
    {
        var dataSource = configured.Substring(configured.IndexOf('=') + 1).Trim().Trim('"');
        dbConnectionString = Path.IsPathRooted(dataSource)
            ? configured
            : $"Data Source={Path.Combine(builder.Environment.ContentRootPath, dataSource)}";
    }
    else
    {
        dbConnectionString = configured;
    }
}

void ConfigureDb(DbContextOptionsBuilder options)
{
    if (usePostgres)
        options.UseNpgsql(dbConnectionString, o => o.MigrationsAssembly("Netipam.Postgres"));
    else
        options.UseSqlite(dbConnectionString);
}

// Identity needs AddDbContext (scoped DbContext).
// Your services prefer IDbContextFactory (singleton factory).
builder.Services.AddDbContext<AppDbContext>(ConfigureDb,
    contextLifetime: ServiceLifetime.Scoped,
    optionsLifetime: ServiceLifetime.Singleton);

builder.Services.AddDbContextFactory<AppDbContext>(ConfigureDb);

// --------------------
// Identity / Auth (cookie sign-in used by the React app and the download endpoints)
// --------------------
builder.Services
    .AddIdentity<ApplicationUser, IdentityRole>(options =>
    {
        options.Password.RequiredLength = 10;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireDigit = true;

        options.SignIn.RequireConfirmedAccount = false;
        options.User.RequireUniqueEmail = false;

        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddDefaultTokenProviders();

// Re-check the security stamp (and reload roles) on every request, so a deleted, demoted or
// password-reset account loses access immediately.
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.LoginPath = "/app/";
    options.AccessDeniedPath = "/app/";

    // API calls get a 401/403. Browser downloads (/export, /backup/export) go to the React app, which shows
    // its sign-in page when needed. No returnUrl is passed along, so there is nothing to open-redirect.
    options.Events.OnRedirectToLogin = ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api"))
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        else
            ctx.Response.Redirect("/app/");
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api"))
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        else
            ctx.Response.Redirect("/app/");
        return Task.CompletedTask;
    };
});

// Authorization policies
builder.Services.AddAuthorization(options =>
{
    // Require auth everywhere by default
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    options.AddPolicy("CanEdit", p => p.RequireRole("Admin", "Editor"));
    options.AddPolicy("AdminOnly", p => p.RequireRole("Admin"));
});

// --------------------
// UniFi options + client
// --------------------
builder.Services.Configure<UnifiOptions>(builder.Configuration.GetSection("Unifi"));
builder.Services.Configure<ProxmoxOptions>(builder.Configuration.GetSection("Proxmox"));
builder.Services.AddHttpClient<UnifiApiClient>()
    .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(services =>
    {
        // Short connect timeout so a firewalled or wrong address fails in seconds, not 20.
        return new SocketsHttpHandler
        {
            // Never follow a redirect: the controller URL is configured, and following one could send
            // the UniFi credentials somewhere else.
            AllowAutoRedirect = false,
            // Check the address actually connected to (a name can resolve differently between calls).
            // A proxy would hide that address, so none is used.
            UseProxy = false,
            ConnectCallback = Netipam.Unifi.RemoteEndpointGuard.ConnectAsync,
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = Netipam.Unifi.ControllerCertificates.Validator("Unifi",
                    Netipam.Unifi.ControllerCertificates.ParsePins(builder.Configuration["Unifi:CertificateSha256"]),
                    services.GetRequiredService<ILogger<UnifiApiClient>>())
            }
        };
    });
builder.Services.AddHttpClient<ProxmoxApiClient>()
    .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(services =>
    {
        // Short connect timeout so an unroutable host fails in seconds, not 100.
        return new SocketsHttpHandler
        {
            // Never follow a redirect (it could carry the API token to another host).
            AllowAutoRedirect = false,
            // Check the address actually connected to (a name can resolve differently between calls).
            // A proxy would hide that address, so none is used.
            UseProxy = false,
            ConnectCallback = Netipam.Unifi.RemoteEndpointGuard.ConnectAsync,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = Netipam.Unifi.ControllerCertificates.Validator("Proxmox",
                    Netipam.Unifi.ControllerCertificates.ParsePins(builder.Configuration["Proxmox:CertificateSha256"]),
                    services.GetRequiredService<ILogger<ProxmoxApiClient>>())
            }
        };
    });

// Per-IP throttle for anything that checks or sets a password. Endpoints opt in with
// RequireRateLimiting("login"), so the limit follows routing rather than the spelling of the path.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) =>
    {
        ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await ctx.HttpContext.Response.WriteAsJsonAsync(new { ok = false, error = "Too many password attempts from this address. Wait a minute and try again." }, ct);
    };
    o.AddPolicy("login", ctx => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

builder.Services.AddResponseCompression(o => o.EnableForHttps = true);

// Behind a reverse proxy, set Netipam:TrustedProxies to the proxy's address or network (comma separated, e.g.
// "172.18.0.0/16") so the client address and https scheme it reports are used. Unset: those headers are ignored.
var trustedProxies = (builder.Configuration["Netipam:TrustedProxies"] ?? "")
    .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);

var app = builder.Build();

if (trustedProxies.Length > 0)
{
    var forwarded = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
    };
    forwarded.KnownProxies.Clear();
    forwarded.KnownIPNetworks.Clear();
    foreach (var entry in trustedProxies)
    {
        if (entry.Contains('/')) forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(entry));
        else forwarded.KnownProxies.Add(IPAddress.Parse(entry));
    }
    app.UseForwardedHeaders(forwarded); // first, so everything after sees the real client and scheme
}

// Migrate + seed Identity (roles + admin user)
if (builder.Configuration.GetValue<bool>("Netipam:AutoMigrate"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (app.Environment.IsDevelopment())
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync("DELETE FROM __EFMigrationsLock;");
        }
        catch
        {
            // Ignore if lock table doesn't exist yet.
        }
    }
    await db.Database.MigrateAsync();

    if (usePostgres)
    {
        await SqliteToPostgresImporter.TryImportAsync(
            app.Services,
            app.Configuration["Netipam:ImportFromSqlite"],
            app.Logger);
    }
}

await IdentitySeed.EnsureSeededAsync(app.Services, app.Configuration);

// Security headers on every response (API, static files, downloads, redirects, errors).
// The built React app loads one module script and one stylesheet from /app/assets and has no inline
// script. 'unsafe-inline' for styles covers React style={} props and inline SVG markup for client-type icons.
const string contentSecurityPolicy =
    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
    "font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; " +
    "frame-ancestors 'none'";
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var h = context.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "same-origin";
        h["Content-Security-Policy"] = contentSecurityPolicy;
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        return Task.CompletedTask;
    });
    await next();
});

// Plain responses for unhandled errors: JSON on /api, a short text message elsewhere. Never exception details.
app.UseExceptionHandler(handler => handler.Run(async ctx =>
{
    var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    var isApi = ctx.Request.Path.StartsWithSegments("/api");
    if (ex is Microsoft.EntityFrameworkCore.DbUpdateException && isApi)
    {
        // Unique-key / foreign-key violations: surface as a conflict instead of a crash.
        ctx.Response.StatusCode = StatusCodes.Status409Conflict;
        await ctx.Response.WriteAsJsonAsync(new { error = "That change conflicts with existing data (a duplicate name, or the item is in use)." });
        return;
    }
    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
    if (isApi)
        await ctx.Response.WriteAsJsonAsync(new { error = "Unexpected server error. Check the Netipam logs for details." });
    else
        await ctx.Response.WriteAsync("Unexpected server error. Check the Netipam logs for details.");
}));

if (!app.Environment.IsDevelopment())
    app.UseHsts();

app.UseHttpsRedirection();

// CSRF: a state-changing request from a browser must come from this site. Browsers send Sec-Fetch-Site
// and/or Origin; non-browser clients (scripts, curl) send neither and are let through (they still need the
// auth cookie). Origin is compared with the Host header, so a reverse proxy that preserves Host works.
static int DefaultPort(string scheme) => string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
static bool IsSameOrigin(HttpRequest request, string origin)
{
    if (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || (o.Scheme != Uri.UriSchemeHttp && o.Scheme != Uri.UriSchemeHttps))
        return false; // includes the literal "null" origin
    var host = request.Host;
    if (!host.HasValue || !string.Equals(o.Host, host.Host, StringComparison.OrdinalIgnoreCase))
        return false;
    // Host without a port means the default port of whatever scheme the browser used (TLS may end at a proxy).
    return host.Port is int p ? o.Port == p : o.Port == DefaultPort(o.Scheme);
}
app.Use(async (context, next) =>
{
    var req = context.Request;
    if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) &&
        !HttpMethods.IsOptions(req.Method) && !HttpMethods.IsTrace(req.Method))
    {
        var site = req.Headers["Sec-Fetch-Site"].ToString();
        var origin = req.Headers.Origin.ToString();
        var crossSite = (site.Length > 0 && site != "same-origin" && site != "none")
                        || (origin.Length > 0 && !IsSameOrigin(req, origin));
        if (crossSite)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Cross-site request blocked." });
            return;
        }
    }
    await next();
});

app.UseResponseCompression();
var spaFiles = new StaticFileOptions
{
    // Vite puts a content hash in every file name under /app/assets, so those never change.
    // index.html must be revalidated or a browser keeps the old app after an upgrade.
    OnPrepareResponse = ctx =>
    {
        if (ctx.Context.Request.Path.StartsWithSegments("/app"))
            ctx.Context.Response.Headers.CacheControl = ctx.Context.Request.Path.StartsWithSegments("/app/assets")
                ? "public,max-age=31536000,immutable"
                : "no-cache";
    }
};
app.UseStaticFiles(spaFiles);

// The React app at /app is the only UI. Any other GET that is not the API, a download, the health check or
// a static file (served above) goes to the React app: classic page paths (bookmarks, old links) map to
// their /app equivalent, everything else to /app/.
var reactPages = new System.Text.RegularExpressions.Regex(
    @"^/(about|access-panel|account/password|admin/users|alerts/(discovery|firmware|offline)|clients(/offline)?|client-types|" +
    @"devices(/\d+/history)?|hosts|ip-history|locations(/\d+/devices)?|logs|racks(/view(/\d+)?)?|search|settings|" +
    @"subnets(/\d+/(ips|clients/offline))?|topology|unifi-import|scan)/?$",
    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
app.Use(async (context, next) =>
{
    var req = context.Request;
    if (HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method))
    {
        var path = req.Path;
        var passThrough =
            path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/app", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/export", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/backup/export", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/health", StringComparison.OrdinalIgnoreCase);
        if (!passThrough)
        {
            var value = path.Value ?? "/";
            context.Response.Redirect(reactPages.IsMatch(value)
                ? "/app" + value.TrimEnd('/') + req.QueryString
                : "/app/");
            return;
        }
    }
    await next();
});
app.UseRouting();

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// --------------------
// Export endpoints
// --------------------
app.MapGet("/export/clients.xlsx", async (ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportClientsAsync(ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "Netipam-Clients.xlsx");
});

app.MapGet("/export/devices.xlsx", async (ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportDevicesAsync(ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "Netipam-Devices.xlsx");
});

app.MapGet("/export/subnets.xlsx", async (ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportSubnetsAsync(ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "Netipam-Subnets.xlsx");
});

app.MapGet("/export/subnets/{subnetId:int}/ips.xlsx", async (int subnetId, ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportSubnetIpsForSubnetAsync(subnetId, ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        $"Netipam-Subnet-{subnetId}-IPs.xlsx");
});

// Health endpoint for orchestrators
app.MapGet("/health", async (AppDbContext db, ILogger<AppDbContext> logger, CancellationToken ct) =>
{
    try
    {
        // Minimal DB check
        await db.Database.ExecuteSqlRawAsync("SELECT 1;", ct);
        return Results.Ok(new { status = "ok" });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // Details go to the log only; /health is anonymous.
        logger.LogWarning(ex, "Health check failed");
        return Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapGet("/export/all.xlsx", async (ExcelExportService exporter, bool? perSubnetTabs, CancellationToken ct) =>
{
    var bytes = await exporter.ExportAllAsync(includePerSubnetTabs: perSubnetTabs == true, ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        perSubnetTabs == true ? "Netipam-All-WithSubnets.xlsx" : "Netipam-All.xlsx");
});

app.MapGet("/export/topology.xlsx", async (ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportTopologyAsync(ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "Netipam-Topology.xlsx");
});

app.MapGet("/export/updater-logs.xlsx", async (ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportUpdaterLogsAsync(ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "Netipam-Updater-Logs.xlsx");
});

app.MapGet("/export/ip-history.xlsx", async (ExcelExportService exporter, CancellationToken ct) =>
{
    var bytes = await exporter.ExportIpHistoryAsync(ct);
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "Netipam-Ip-History.xlsx");
});

// --------------------
// Backup endpoints (JSON)
// --------------------
app.MapGet("/backup/export", async (BackupService backup, CancellationToken ct) =>
{
    var bytes = await backup.ExportAsync(ct);
    var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmm");
    return Results.File(bytes, "application/json", $"Netipam-Backup-{stamp}.json");
}).RequireAuthorization("AdminOnly");

// React front end (built from /web into wwwroot/app). Client-side routes fall back to index.html.
app.MapNetipamApi();
app.MapFallbackToFile("/app/{*path}", "app/index.html", spaFiles).AllowAnonymous();

app.Run();
