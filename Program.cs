using COMS_MVC.Data;
using COMS_MVC.Hubs;
using COMS_MVC.Models;
using COMS_MVC.Services;
using COMS_MVC.Helpers;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ---- Diagnostic crash capture (temporary instrumentation) ----
// Records the exact exception + stack trace for an unhandled exception on a
// background thread/finalizer, or an unobserved Task, BEFORE the runtime tears
// the process down. This turns the next silent termination (VS exit code
// 0xFFFFFFFF / ERR_CONNECTION_REFUSED) into a precise exception + stack so the
// real cause can be identified instead of guessed. Behavior-neutral: it only
// observes/logs and never alters request handling.
static void WriteCrashLog(string kind, Exception? ex)
{
    try
    {
        var line = $"[{DateTime.UtcNow:O}] {kind}{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}";
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash-unhandled.log"), line); }
        catch { File.AppendAllText(Path.Combine(Path.GetTempPath(), "coms-crash-unhandled.log"), line); }
        Console.Error.WriteLine($"[CRASH-CAPTURE] {kind}: {ex?.GetType().FullName}: {ex?.Message}");
    }
    catch { /* a crash handler must never throw */ }
}

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    WriteCrashLog("AppDomain.UnhandledException", e.ExceptionObject as Exception);
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
    e.SetObserved();
};

// Railway (and similar hosts) inject PORT — listen on 0.0.0.0:$PORT.
// Locally PORT is unset, so launchSettings.json (http://localhost:5070) applies.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

// TLS ends at Railway's proxy — honor X-Forwarded-* headers.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=coms.db";

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddIdentity<ApplicationUser, IdentityRole<int>>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 6;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequireUppercase = true;
    // LGU demo password (LGU@COMS123!) is uppercase-only by requirement, so lowercase
    // cannot be mandatory at the Identity level. Registration forms may still enforce
    // a stricter mixed-case rule on top of this baseline.
    options.Password.RequireLowercase = false;
    options.Password.RequiredUniqueChars = 1;
    options.SignIn.RequireConfirmedAccount = false;
    // Display usernames may contain a space ("Manok Manok"): login,
    // uniqueness checks, and account management all key off the normalized
    // (upper-cased, end-trimmed) value, so inner spaces are safe. Views
    // render usernames HTML-encoded. Keep in sync with the RegisterViewModel
    // username pattern and the login trim behavior in AccountController.
    options.User.AllowedUserNameCharacters =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+ ";
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    options.Lockout.MaxFailedAccessAttempts = 5;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddSignInManager()
.AddRoles<IdentityRole<int>>()
.AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Dashboard/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
});

builder.Services.Configure<SimulationOptions>(builder.Configuration.GetSection("DemoSettings"));

// Gzip/Brotli for text responses (HTML, CSS, JS, JSON, SVG). No behavior
// change — the middleware only encodes bytes on the wire.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
});

// Email via Brevo HTTPS API (port 443 — works where SMTP ports are blocked).
// Production (Railway) provides: Brevo__ApiKey, Brevo__SenderEmail.
// Local dev may still use the legacy shape: Email:ApiKey / Email:SenderEmail
// (user-secrets), kept as a fallback. Never commit a real key.
builder.Services.Configure<BrevoOptions>(o =>
{
    builder.Configuration.GetSection("Brevo").Bind(o);
    if (string.IsNullOrWhiteSpace(o.ApiKey))
        o.ApiKey = builder.Configuration["Email:ApiKey"] ?? string.Empty;
    if (string.IsNullOrWhiteSpace(o.SenderEmail))
        o.SenderEmail = builder.Configuration["Email:SenderEmail"] ?? string.Empty;
    // SenderName defaults to "COMS", so test the Brevo key itself or the legacy name is never used.
    var legacyName = builder.Configuration["Email:SenderName"];
    if (string.IsNullOrWhiteSpace(builder.Configuration["Brevo:SenderName"]) && !string.IsNullOrWhiteSpace(legacyName))
        o.SenderName = legacyName;
    if (string.IsNullOrWhiteSpace(o.SenderName))
        o.SenderName = "COMS";
});
builder.Services.AddHttpClient<IEmailService, BrevoEmailService>(client =>
{
    client.BaseAddress = new Uri("https://api.brevo.com/v3/");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddScoped<IOtpService, OtpService>();

// Photo authenticity (offline heuristic; runs after report save, never blocks it).
// Optional Railway/config shape:
//   ImageVerification__Enabled=true, ImageVerification__Provider=Heuristic
builder.Services.Configure<ImageVerificationOptions>(builder.Configuration.GetSection("ImageVerification"));
builder.Services.AddScoped<IImageVerificationService, HeuristicImageVerificationService>();

// Photo content relevance (offline pixel heuristic; runs synchronously during
// report submission and blocks irrelevant/unclear photos before anything saves).
// Optional Railway/config shape: ImageRelevance__Enabled=false
builder.Services.Configure<ImageRelevanceOptions>(builder.Configuration.GetSection("ImageRelevance"));
builder.Services.AddScoped<IImageRelevanceService, ImageRelevanceService>();
builder.Services.Configure<TextModerationOptions>(builder.Configuration.GetSection("TextModeration"));
builder.Services.AddSingleton<ITextModerationService, TextModerationService>();
builder.Services.AddScoped<ITicketModerationService, TicketModerationService>();

// Cebu report-area polygons (single source of truth for the permitted
// reporting area on the resident report map; client and server read the same file).
// reporting area on the resident report map; client and server read the same file).
builder.Services.AddSingleton<ICebuBoundaryService, CebuBoundaryService>();

// Flood News (keyless public RSS: GDACS + PH news). Fetch-on-demand with
// IMemoryCache; last good result is served stale on provider failure.
builder.Services.Configure<FloodNewsOptions>(builder.Configuration.GetSection("FloodNews"));
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<IFloodNewsService, FloodNewsService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("COMS-FloodNews/1.0");
    // RSS feeds are small (~100KB-1MB); refuse multi-100MB responses from a
    // compromised/misbehaving feed before they are buffered into memory.
    client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
});

// Password-reset tokens expire after 1 hour (secure default).
builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
{
    options.TokenLifespan = TimeSpan.FromHours(1);
});

builder.Services.AddScoped<ISensorService, SensorService>();
builder.Services.AddScoped<IAlertService, AlertService>();
builder.Services.AddScoped<IFloodRiskService, FloodRiskService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IReportDraftService, ReportDraftService>();
builder.Services.AddScoped<IDataSeeder, DataSeeder>();
builder.Services.AddScoped<ILookupService, LookupService>();

builder.Services.AddHostedService<SensorSimulationService>();

// Periodic cleanup of alerts older than the retention window (default 5h).
// One hosted service instance sweeps on an interval (no per-request cleanup,
// no overlapping runs) with a fresh DI scope per sweep. All alert read paths
// filter with the same AlertRetentionOptions window so dashboards, resident
// views, and flood risk scoring only ever see fresh data.
// Railway override shape: AlertRetention__RetentionHours, AlertRetention__CleanupIntervalMinutes
builder.Services.Configure<AlertRetentionOptions>(
    builder.Configuration.GetSection(AlertRetentionOptions.SectionName));
builder.Services.AddHostedService<AlertRetentionService>();

// Two-factor authentication (TOTP authenticator app) and trusted devices.
// TrustedDeviceDays is the 30-day device-trust window. Expiration is always
// enforced against the server clock and the hashed token stored in PostgreSQL.
// Railway override shape: TwoFactor__TrustedDeviceDays
builder.Services.Configure<TwoFactorOptions>(
    builder.Configuration.GetSection(TwoFactorOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<ITrustedDeviceService, TrustedDeviceService>();
builder.Services.AddHostedService<TrustedDeviceCleanupService>();

// Flood-risk assessment retention. Only transient assessment-history rows are
// removed; the latest assessment per canal and all sensor/alert history are
// preserved. Railway override shape:
//   FloodRiskRetention__RetentionHours, FloodRiskRetention__CleanupIntervalMinutes
builder.Services.Configure<FloodRiskRetentionOptions>(
    builder.Configuration.GetSection(FloodRiskRetentionOptions.SectionName));
builder.Services.AddHostedService<FloodRiskRetentionService>();

builder.Services.AddSignalR()
    .AddJsonProtocol();

builder.Services.AddControllersWithViews()
    .AddMvcOptions(options =>
    {
        options.Filters.Add<AutoValidateAntiforgeryTokenAttribute>();
    });

// Abuse prevention: fixed-window limiter applied ONLY to authentication
// POST endpoints (login, register, OTP verify/resend, forgot/reset password)
// via [EnableRateLimiting("auth")]. 10 attempts per minute, partitioned by
// remote IP + submitted username. In-memory per instance, which matches this
// app's single-instance Railway deployment; multi-instance deployments would
// need a shared store. Rejected requests return HTTP 429.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            AuthRateKeys.KeyFor(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// Uploads are validated at 5MB per file (ImageUploadValidator). Cap the
// multipart parser below the 128MB default so oversized request bodies are
// rejected early instead of buffered and parsed.
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 8 * 1024 * 1024; // 8MB: 5MB photo + form fields
});

var app = builder.Build();

// Must run before any middleware that reads scheme/host (redirects, auth, links).
app.UseForwardedHeaders();

// Baseline security headers. Deliberately no Content-Security-Policy: the
// app uses inline scripts/styles plus local Leaflet/Chart.js bundles, and a
// CSP would break working pages without a full script-inventory audit.
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.Migrate();

    var seeder = scope.ServiceProvider.GetRequiredService<IDataSeeder>();
    await seeder.SeedAsync();
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Dashboard/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
// Must run before any middleware that serves responses (static files, MVC).
app.UseResponseCompression();

// Ticket photos are private: legacy files under wwwroot/uploads/tickets must only
// be reachable through the authorized /Images/{ticketId} endpoint, never directly.
// Runs before static files and endpoint routing (MapStaticAssets) so both are blocked.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads/tickets", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

// Fingerprinted static assets (asp-append-version adds ?v=) are immutable:
// cache them for a year. Unversioned requests keep default ETag/304 behavior.
// Dynamic HTML, auth, and API responses are never affected (wwwroot only).
// .geojson is not in the default content-type map (unknown extensions 404),
// so register the standard media type explicitly.
var staticContentTypeProvider = new FileExtensionContentTypeProvider();
staticContentTypeProvider.Mappings[".geojson"] = "application/geo+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticContentTypeProvider,
    OnPrepareResponse = ctx =>
    {
        if (ctx.Context.Request.Query.ContainsKey("v"))
        {
            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        }
    }
});
app.UseRouting();
// Rate limiter must be after UseRouting (endpoint metadata) and before the
// endpoints that opt in via [EnableRateLimiting].
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.Use(async (context, next) =>
{
    await next();
    if (context.Response.StatusCode == 404 && !context.Response.HasStarted)
    {
        var path = context.Request.Path;
        // Friendly error page for PAGE navigations only. Asset/API/fetch
        // requests (images, fonts, JSON, ...) must keep their clean 404:
        // redirecting them to an HTML page serves an HTML (compressed) body
        // under an image/JSON URL, which poisons edge caches keyed by that
        // URL and surfaces in browsers as decoding/resource failures
        // (e.g. net::ERR_CONTENT_DECODING_FAILED on announcement images
        // whose uploaded file no longer exists on the host's ephemeral disk).
        var acceptsHtml = context.Request.Headers.Accept.ToString()
            .Contains("text/html", StringComparison.OrdinalIgnoreCase);
        var looksLikeFile = Path.GetExtension(path.Value ?? string.Empty).Length > 0;
        if (acceptsHtml && !looksLikeFile
            && !path.StartsWithSegments("/Dashboard/HttpError")
            && !path.StartsWithSegments("/Dashboard/Error")
            && !path.StartsWithSegments("/Dashboard/AccessDenied"))
        {
            context.Response.Redirect("/Dashboard/HttpError");
        }
    }
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Dashboard}/{action=Index}/{id?}")
    .WithStaticAssets();

app.MapHub<MonitoringHub>("/monitoringhub");
app.MapHub<SupportHub>("/supporthub");

// Liveness probe for the host (Railway/Docker). No auth, no DB touch.
app.MapGet("/health", () => Results.Ok(new { status = "healthy", time = DateTime.UtcNow }));

app.Run();

public partial class Program { }
