using System.Threading.RateLimiting;
using JasperFx;
using Lupira.Auth.Jwt;
using Lupira.Depz;
using Lupira.Hosting.Defaults;
using Lupira.Hosting.Health;
using Lupira.Hosting.Observability;
using Lupira.Hosting.OpenApi;
using Lupira.Hosting.Problems;
using Lupira.Postgres.Health;
using LupiraMtgApi.Catalog.Data;
using LupiraMtgApi.Catalog.Infrastructure.Storage;
using LupiraMtgApi.Collections.Data;
using LupiraMtgApi.Dependencies;
using LupiraMtgApi.Endpoints.Admin;
using LupiraMtgApi.Endpoints.Cards;
using LupiraMtgApi.Endpoints.Collections;
using LupiraMtgApi.Endpoints.Me;
using LupiraMtgApi.Endpoints.Scans;
using LupiraMtgApi.Endpoints.Selections;
using LupiraMtgApi.Endpoints.Sets;
using LupiraMtgApi.Handlers;
using LupiraMtgApi.Pricing.Data;
using LupiraMtgApi.Recognition.Data;
using LupiraMtgApi.Recognition.Infrastructure.Ocr;
using LupiraMtgApi.Workers;
using Marten;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Weasel.Core;

// `dotnet-getdocument` (Microsoft.Extensions.ApiDescription.Server's build-time
// OpenAPI emitter) loads this assembly and runs Main() to obtain the document
// provider — but it never calls `app.Run()`. When we detect that mode, we
// skip startup work that needs external services (DB migrate, etc.) so the
// build can complete on a developer machine without Postgres available.
var isOpenApiBuild = Environment.GetCommandLineArgs()
    .Any(a => a.Contains("getdocument", StringComparison.OrdinalIgnoreCase));

// One-shot schema apply: `dotnet run -- --apply-schema` applies EF migrations + Marten schema
// and exits. Production composes with AutoCreate.None and runs this deliberately, never
// auto-migrating on a normal boot.
var applySchema = args.Contains("--apply-schema");

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

builder.Services
    .AddMarten(opts =>
    {
        opts.Connection(connectionString);
        opts.DatabaseSchemaName = "users";
        // Store enums as strings (not integers) so reordering/inserting an enum value can't reinterpret
        // stored documents; matches the platform convention across the Lupira APIs.
        opts.UseSystemTextJsonForSerialization(EnumStorage.AsString);

        // Prod controls schema explicitly (see --apply-schema); only dev auto-creates.
        opts.AutoCreateSchemaObjects = builder.Environment.IsDevelopment()
            ? AutoCreate.CreateOrUpdate
            : AutoCreate.None;

        // Each context contributes its own document registrations.
        CollectionsMartenRegistrations.Configure(opts);
        RecognitionMartenRegistrations.Configure(opts);
    })
    .UseLightweightSessions();

// Build the EF data source explicitly so we can enable dynamic JSON — required
// to (de)serialize List<CardFace> (CardPrinting.Faces) against a jsonb column
// under Npgsql 8+, which otherwise refuses to handle unmapped complex types.
var efDataSourceBuilder = new Npgsql.NpgsqlDataSourceBuilder(connectionString);
efDataSourceBuilder.EnableDynamicJson();
var efDataSource = efDataSourceBuilder.Build();

builder.Services.AddDbContext<LupiraMtgDbContext>(opts =>
{
    opts.UseNpgsql(efDataSource, npgsql =>
    {
        npgsql.MigrationsHistoryTable("__EFMigrationsHistory", LupiraMtgDbContext.Schema);
    });
});

// Pricing context — typed decimal columns (no jsonb), so a plain connection is enough; its own
// migrations chain lives in the `prices` schema, separate from Catalog's `cards.__EFMigrationsHistory`.
builder.Services.AddDbContext<PricingDbContext>(opts =>
{
    opts.UseNpgsql(connectionString, npgsql =>
    {
        npgsql.MigrationsHistoryTable("__EFMigrationsHistory", PricingDbContext.Schema);
    });
});

// Liveness (/livez) + readiness (/readyz, pings Postgres) probes.
builder.Services.AddLupiraHealth().AddReadyCheck<DatabaseReadyCheck>("postgres");

// The three bounded contexts — each registers its own Application + Infrastructure services.
builder.Services.AddCatalog(builder.Configuration);
builder.Services.AddRecognition(builder.Configuration);
builder.Services.AddCollections();
builder.Services.AddPricing(builder.Configuration);

// Non-gating dependency probe (/depz): edges derive from the same config the contexts bind.
builder.Services.AddLupiraDepz(o =>
{
    builder.Configuration.GetSection(DepzOptions.SectionName).Bind(o);
    o.ServiceName = "lupira-mtg-api";
    o.MeterName = "LupiraMtgApi.Depz";
    o.MetricPrefix = "mtg";
});
builder.Services.AddLupiraDepzTargets(DependencyTargets.From(
    builder.Configuration.GetSection("Florence").Get<FlorenceOcrOptions>() ?? new FlorenceOcrOptions(),
    builder.Configuration.GetSection("S3").Get<S3ImageStoreOptions>() ?? new S3ImageStoreOptions()));

// Cross-context Scryfall sync orchestration lives in the host (it writes Catalog data + images and
// rebuilds Recognition's indexes, so it sits above both contexts).
builder.Services.Configure<ScryfallSyncOptions>(builder.Configuration.GetSection("ScryfallSync"));
builder.Services.AddSingleton<ScryfallSyncRunner>();
builder.Services.AddHostedService<ScryfallSyncJob>();

// Host transport adapters (thin) over the context Application services.
builder.Services.AddScoped<CardCatalogHandler>();
builder.Services.AddScoped<CardPriceHistoryHandler>();
builder.Services.AddScoped<SetsHandler>();
builder.Services.AddScoped<SetTypeWeightHandler>();
builder.Services.AddScoped<ScanHandler>();
builder.Services.AddScoped<ScanFeedbackHandler>();
builder.Services.AddScoped<ScanHistoryHandler>();
builder.Services.AddScoped<CollectionsHandler>();
builder.Services.AddScoped<SelectionsHandler>();
builder.Services.AddScoped<MyCardsHandler>();
builder.Services.AddScoped<MeHandler>();
builder.Services.AddScoped<AdminSyncHandler>();

builder.Services.AddLupiraProblems();

builder.Services.AddOpenApi("v1", options => options.AddLupiraConventions(o =>
{
    o.Title = "Lupira MTG API";
    o.Description =
        "Backend for the Lupira MTG mobile app — Magic: The Gathering card metadata, " +
        "scan-based recognition, and per-user collection management. " +
        "Authenticate with a Bearer token issued by Authentik (OIDC).";
    o.Security = ApiSecurity.Bearer(
        "Authentik OIDC access token (authorization-code + PKCE, public client `lupira-mtg`). " +
        "Send as `Authorization: Bearer <jwt>`.");
}));

builder.AddLupiraJwt(o =>
{
    o.SectionName = "Auth";
    o.Validation = JwtValidationProfile.RawClaims;
    o.RelaxHttpsMetadataInDevelopment = false;
    o.McpChallenge = false;
    o.RequireConfig = OidcConfigRequirement.None;
    o.DevScheme = null;
});
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    var permitsPerMinute = builder.Configuration.GetValue("RateLimit:RequestsPerMinute", 120);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var key = ctx.User.FindFirst("sub")?.Value
               ?? ctx.Connection.RemoteIpAddress?.ToString()
               ?? "anon";
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = permitsPerMinute,
            TokensPerPeriod = permitsPerMinute,
            ReplenishmentPeriod = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});

var allowedOrigins = builder.Configuration.GetSection("Auth:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
if (allowedOrigins.Length > 0)
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
        p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));
}

builder.AddLupiraDefaults(o =>
{
    o.CaseInsensitiveProperties = true;
    o.ForwardedHeaders = ForwardedHeaders.None;
    o.StatusCodePagesExcludedPrefixes = [];
});

builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4_000_000);

builder.AddLupiraTelemetry("lupira-mtg-api");

var app = builder.Build();

// One-shot schema apply (prod): EF migrations + Marten schema, then exit.
if (applySchema)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<LupiraMtgDbContext>();
    await db.Database.MigrateAsync();
    var pricingDb = scope.ServiceProvider.GetRequiredService<PricingDbContext>();
    await pricingDb.Database.MigrateAsync();
    var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
    await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    Console.WriteLine("Schema applied.");
    return;
}

// Dev convenience: auto-apply EF migrations on boot. Prod uses --apply-schema instead.
if (!isOpenApiBuild && app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<LupiraMtgDbContext>();
    await db.Database.MigrateAsync();
    var pricingDb = scope.ServiceProvider.GetRequiredService<PricingDbContext>();
    await pricingDb.Database.MigrateAsync();
}

if (allowedOrigins.Length > 0) app.UseCors();
app.UseLupiraDefaults();
app.UseExceptionHandler();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapLupiraOpenApi(o => o.Title = "Lupira MTG API");

app.MapLupiraHealth();
app.MapDepz();

app.MapWhoAmI().RequireAuthorization();

app.MapScan().RequireAuthorization();
app.MapScanFeedback().RequireAuthorization();
app.MapAdminSync().RequireAuthorization();
app.MapSetTypeWeights();
app.MapMyCards().RequireAuthorization();
app.MapScanHistory();

app.MapCards();
app.MapSets();
app.MapCollections();
app.MapSelections();

app.Run();

// Exposed for WebApplicationFactory<Program> in the integration tests.
public partial class Program;
