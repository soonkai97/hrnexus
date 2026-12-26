using System.Text.Json;
using System.Threading.RateLimiting;
using FluentValidation;
using Hangfire;
using HRNexus.Api.Authorization;
using HRNexus.Api.Converters;
using HRNexus.Api.Health;
using HRNexus.Api.Logging;
using HRNexus.Api.Middleware;
using HRNexus.Api.ModelBinders;
using HRNexus.Application.Auth.Commands;
using HRNexus.Infrastructure;
using HRNexus.Infrastructure.Auth;
using HRNexus.Infrastructure.Hubs;
using HRNexus.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Formatting.Compact;

// Phase-2 sink is env-gated: set Seq__ServerUrl (e.g. http://seq:5341) to ship structured logs to
// Seq for search/dashboards/alerts. Unset (local/CI) → console + rolling JSON file exactly as before.
var seqServerUrl = Environment.GetEnvironmentVariable("Seq__ServerUrl");
var loggerConfig = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    // Stamp CorrelationId + authenticated StaffId on every event for the current request.
    .Enrich.With<HttpContextEnricher>()
    // Console stays human-readable; {Properties:j} surfaces CorrelationId/StaffId inline for local dev.
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    // File is structured JSON (one object per line) — greppable by CorrelationId/StaffId.
    .WriteTo.File(new CompactJsonFormatter(), "logs/hrnexus-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7);
if (!string.IsNullOrWhiteSpace(seqServerUrl))
    loggerConfig.WriteTo.Seq(seqServerUrl, apiKey: Environment.GetEnvironmentVariable("Seq__ApiKey"));
Log.Logger = loggerConfig.CreateLogger();

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog();
// Required so HttpContextEnricher (and its AsyncLocal-backed accessor) sees the per-request context.
builder.Services.AddHttpContextAccessor();

// ── Signing and encryption keys ───────────────────────────────────────────────
// The repository is public, so a key from its files is no secret: with that signing key anyone can write an administrator's
// token. Outside Development the API does not start with one. Only the encryption key can be let through, because a database
// already encrypted with a public key cannot be read with another; the signing key can always be replaced, so it never is.
{
    var isDevelopment = builder.Environment.IsDevelopment();
    void RequireOwnKey(string setting, string variable, bool allowed, string advice)
    {
        var name = $"{variable} ({setting.Replace(":", "__")} when the API runs without Docker)";
        var key = builder.Configuration[setting];
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"{name} is not set. {advice}");
        if (!KeySafety.IsUnsafe(key)) return;
        var problem = $"SECURITY: {name} is shorter than {KeySafety.MinLength} characters or is a key published with the source code. {advice}";
        if (!allowed) throw new InvalidOperationException(problem);
        Log.Error("{Problem} Started anyway because that is allowed here; never expose this instance.", problem);
    }

    RequireOwnKey("Jwt:Key", "JWT_SECRET", isDevelopment, "Generate one with: openssl rand -hex 32. Changing it only signs everyone out.");
    RequireOwnKey("Pii:Key", "PII_ENCRYPTION_KEY", isDevelopment || builder.Configuration.GetValue<bool>("Security:AllowPublicEncryptionKey"),
        "For a NEW database generate one with: openssl rand -hex 32. A database that already has data was encrypted with the current key: " +
        "do not replace it, the data becomes unreadable. To keep using such a database on your own computer set ALLOW_PUBLIC_ENCRYPTION_KEY=true " +
        "(Security__AllowPublicEncryptionKey).");
}

// ── Services ──────────────────────────────────────────────────────────────────
// Force all incoming DateTime (query params + JSON body) to Kind=Utc.
// Prevents "Cannot write DateTime with Kind=Unspecified" on PostgreSQL timestamptz columns.
builder.Services.AddControllers(o =>
{
    o.ModelBinderProviders.Insert(0, new UtcDateTimeModelBinderProvider());
})
.AddJsonOptions(o =>
{
    o.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
    o.JsonSerializerOptions.Converters.Add(new NullableUtcDateTimeJsonConverter());
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "HRNexus API", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new()
    {
        Name   = "Authorization",
        Type   = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
    });
    c.AddSecurityRequirement(new()
    {
        [new() { Reference = new() { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
    });
});

builder.Services.AddMediatR(cfg =>
{
    cfg.RegisterServicesFromAssembly(typeof(LoginCommand).Assembly);
    // Behaviors run outermost-first: logging wraps everything (so it times validation too),
    // then validation runs before the handler.
    cfg.AddOpenBehavior(typeof(HRNexus.Application.Common.Behaviors.LoggingBehavior<,>));
    cfg.AddOpenBehavior(typeof(HRNexus.Application.Common.Behaviors.ValidationBehavior<,>));
});
// Auto-register any FluentValidation validators in the Application assembly (none yet — the
// ValidationBehavior is a no-op until a command adds one; existing commands validate inline).
builder.Services.AddValidatorsFromAssembly(typeof(LoginCommand).Assembly);
builder.Services.AddInfrastructure(builder.Configuration);

// Permission-based authorization. Controllers use [Authorize(Policy = "perm:<key>")]; the policy
// provider builds each requirement on the fly and the handler resolves it against IPermissionResolver.
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();

// ── Health checks ───────────────────────────────────────────────────────────
// /health/live  = process is up (no dependency probes) — liveness.
// /health/ready = database reachable — readiness gating for orchestrators / load balancers.
// The existing /api/health (HealthController) is left untouched — maintenance mode polls it.
builder.Services.AddHealthChecks()
    .AddCheck<DbReadyHealthCheck>("database", tags: ["ready"]);

// ── OpenTelemetry (traces + metrics) ──────────────────────────────────────────
// Env-gated: set OTEL_EXPORTER_OTLP_ENDPOINT (e.g. an OTLP collector, or Seq's OTLP ingest for
// traces) to export. Unset (local/CI) → OTel is not wired at all, zero overhead. ASP.NET +
// HttpClient spans, plus runtime/ASP.NET metrics, tagged with the service name.
var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]
                ?? builder.Configuration["Otel:Endpoint"];
if (!string.IsNullOrWhiteSpace(otlpEndpoint))
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r.AddService("hrnexus-api"))
        .WithTracing(t => t
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint)))
        .WithMetrics(m => m
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation()
            .AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint)));
}

// ── Rate limiting ───────────────────────────────────────────────────────────
// Per-IP fixed-window limiter on the auth endpoints. This is the FLOOD/credential-stuffing
// defence (many accounts probed from one source); per-account lockout (see LoginCommand) is
// the complementary single-account brute-force defence. The "auth" policy is applied via
// [EnableRateLimiting("auth")] on AuthController; reading who is signed in (GET me, me/permissions) does not count.
const string AuthRateLimitPolicy = "auth";
// Coarse anti-flood ceiling, NOT the primary brute-force control (that's the per-account lockout
// in LoginCommand, which a shared IP can't dilute). Whole venues sit behind ONE wifi/NAT public IP,
// so at shift change dozens of legitimate staff log in from the same IP — the limit must clear that
// burst comfortably while still capping a genuine flood. Tunable via config (RateLimit:Auth*) so ops
// can adjust per environment without a code change; tests set it low to exercise the 429 path.
var authPermitLimit   = builder.Configuration.GetValue<int?>("RateLimit:AuthPermitLimit")   ?? 100;
var authWindowSeconds = builder.Configuration.GetValue<int?>("RateLimit:AuthWindowSeconds") ?? 60;
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (ctx, token) =>
    {
        ctx.HttpContext.Response.ContentType = "application/json";
        await ctx.HttpContext.Response.WriteAsync(
            JsonSerializer.Serialize(new { error = "Too many requests. Please slow down and try again shortly." }),
            token);
    };
    options.AddPolicy(AuthRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = authPermitLimit,
                Window      = TimeSpan.FromSeconds(authWindowSeconds),
                QueueLimit  = 0,
            }));
});

builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(
        builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? ["http://localhost:4200", "http://localhost:4300"])
     .AllowAnyHeader()
     .AllowAnyMethod()
     .AllowCredentials()
     // Let browser JS read the correlation id off the response (for FE error reporting in a later phase).
     .WithExposedHeaders(HRNexus.Api.Middleware.CorrelationIdMiddleware.HeaderName)));

// ── App pipeline ──────────────────────────────────────────────────────────────
var app = builder.Build();

// Ensure DB schema exists and seed demo data on startup
await using (var scope = app.Services.CreateAsyncScope())
{
    var db     = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var hasher = scope.ServiceProvider.GetRequiredService<HRNexus.Application.Common.Interfaces.IPasswordHasher>();
    await db.Database.MigrateAsync();
    // Before anything is written: a second key would leave the database half in one key and half in the other.
    await HRNexus.Infrastructure.Persistence.EncryptionKeyCheck.EnsureItReadsTheDatabaseAsync(
        db, scope.ServiceProvider.GetRequiredService<HRNexus.Application.Common.Interfaces.IFieldEncryptor>());
    await HRNexus.Infrastructure.Persistence.SeedData.SeedDemoUsersAsync(db, hasher, builder.Configuration["FirstAdmin:Password"]);
    // Encrypt any pre-existing plaintext PII left over from before field encryption (idempotent).
    await HRNexus.Infrastructure.Persistence.PiiBackfill.EncryptExistingAsync(db);
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Behind nginx the api only ever sees the proxy's container IP. nginx forwards the real client
// in X-Forwarded-For / X-Real-IP, so honour it FIRST — otherwise Connection.RemoteIpAddress is the
// proxy and the per-IP rate limiter degenerates into a single global bucket (false 429s at shift
// change). KnownProxies/Networks are cleared because only nginx can reach this container (internal
// docker network, no host port in prod), so the forwarded header is trusted.
// XForwardedProto is also honoured so Request.IsHttps reflects the ORIGINAL client scheme (nginx
// terminates TLS and proxies to the api over http). The auth cookies key their Secure flag off this,
// so it must be accurate: https at the edge → Secure cookies in prod; plain http on the local stack
// → non-Secure (or the browser would silently drop them).
var forwardedOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
};
forwardedOptions.KnownIPNetworks.Clear();
forwardedOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedOptions);

// (Security response headers — X-Content-Type-Options, X-Frame-Options, X-XSS-Protection,
// Referrer-Policy, Permissions-Policy — are already applied at the nginx edge for ALL responses,
// including the SPA HTML. An API-level duplicate produced invalid doubled values, so it's omitted.)

// First after IP resolution: assign/echo the correlation id so it's present in HttpContext.Items
// before anything (including ExceptionMiddleware) logs.
app.UseMiddleware<CorrelationIdMiddleware>();
// One structured completion log per request (method, path, status, elapsed ms), carrying the
// CorrelationId/StaffId enrichers — request-level observability in both the file and Seq.
app.UseSerilogRequestLogging();
app.UseMiddleware<ExceptionMiddleware>();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<OwnPasswordMiddleware>();
app.UseAuthorization();
// Hangfire dashboard — development only; not exposed in production builds
if (app.Environment.IsDevelopment())
    app.UseHangfireDashboard("/hangfire");
app.MapControllers();
app.MapHub<ShiftHub>("/hubs/shift");

// Liveness has no dependency probes; readiness includes the "ready"-tagged DB check.
app.MapHealthChecks("/health/live",  new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = static c => c.Tags.Contains("ready") });

DependencyInjection.RegisterHangfireJobs(app.Services);

app.Run();

// Exposed so the integration test project can host the real pipeline via WebApplicationFactory<Program>.
public partial class Program;
