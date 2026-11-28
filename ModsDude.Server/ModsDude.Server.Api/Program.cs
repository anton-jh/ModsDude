using Asp.Versioning;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModsDude.Server.Api.Accounts;
using ModsDude.Server.Api.Admin;
using ModsDude.Server.Api.Builds;
using ModsDude.Server.Api.Deploy;
using ModsDude.Server.Api.Endpoints;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Api.Health;
using ModsDude.Server.Api.Maintenance;
using ModsDude.Server.Api.ModHub;
using ModsDude.Server.Api.Middleware.UserLoading;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Application.Services;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Retention;
using ModsDude.Server.Persistence.Statistics;
using ModsDude.Server.Persistence.Storage;
using ModsDude.Server.ModHub;
using ModsDude.Server.ModHub.Extensions;
using ModsDude.Server.Storage.Extensions;
using NSwag;
using NSwag.AspNetCore;
using NSwag.Generation.Processors.Security;
using System.Reflection;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// The OpenAPI document is written at build time by running this entry point against a server that never
// listens (see scripts/openapi.ps1). Everything that reaches outside the process - the database, storage,
// Hangfire - is skipped then: the document needs none of it, and describing the API is no reason to touch
// real data.
var isDescribingOnly = Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

// Names only: an integer would bind to any value of the enum's underlying type, defined or not.
builder.Services
    .ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    });
builder.Services
    .Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    });

// A request that cannot be bound throws in every environment, so ApiExceptionHandler answers it with a
// problem type instead of the framework answering with a bare 400.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// Required by UseExceptionHandler without a path or delegate. ApiExceptionHandler answers everything
// first, so it never writes a body itself.
builder.Services.AddProblemDetails();

builder.Services
    .AddEndpointsApiExplorer()
    .AddOpenApiDocument(config =>
    {
        config.Title = "ModsDude Server";
        config.AddSecurity("ModsDude", new OpenApiSecurityScheme
        {
            Type = OpenApiSecuritySchemeType.OAuth2,
            Flows = new OpenApiOAuthFlows
            {
                AuthorizationCode = new OpenApiOAuthFlow
                {
                    AuthorizationUrl = ConnectEndpoints.AuthorizePath,
                    TokenUrl = ConnectEndpoints.TokenPath,
                    RefreshUrl = ConnectEndpoints.TokenPath,
                    Scopes =
                    {
                        { "openid", "OpenID" },
                        { "offline_access", "Offline access" },
                        { AccountTokens.ApiScope, "The ModsDude API" }
                    }
                }
            }
        });
        config.OperationProcessors.Add(new AspNetCoreOperationSecurityScopeProcessor("ModsDude"));

        // Relative, so the document says "wherever this is served" rather than naming a machine. Written
        // at build time there is no request to take a host from, and without any server at all NSwag's
        // client template assigns BaseUrl from a constructor parameter it never declares.
        config.PostProcess = document => document.Servers.Add(new OpenApiServer { Url = "/" });
    });

builder.Services
    .AddApiVersioning(options =>
    {
        options.DefaultApiVersion = new ApiVersion(1);
        options.ReportApiVersions = true;
        options.AssumeDefaultVersionWhenUnspecified = true;
        options.ApiVersionReader = new UrlSegmentApiVersionReader();
    })
    .AddMvc()
    .AddApiExplorer(options =>
    {
        options.GroupNameFormat = "'v'V";
        options.SubstituteApiVersionInUrl = true;
    });

builder.AddAccounts(isDescribingOnly);

builder.Services
    .Configure<AdminOptions>(builder.Configuration.GetSection(AdminOptions.SectionName))
    .AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, AdminAuthenticationHandler>(AdminAuthenticationHandler.SchemeName, null);

builder.Services
    .Configure<DeployOptions>(builder.Configuration.GetSection(DeployOptions.SectionName))
    .AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, DeployAuthenticationHandler>(DeployAuthenticationHandler.SchemeName, null);

builder.Services
    .AddAuthorizationBuilder()
    .AddPolicy(AdminAuthenticationHandler.PolicyName, policy => policy
        .AddAuthenticationSchemes(AdminAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser())
    .AddPolicy(DeployAuthenticationHandler.PolicyName, policy => policy
        .AddAuthenticationSchemes(DeployAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser());

builder.Services.AddScoped<IAdminMemberships, AdminMemberships>();

builder.Services.AddSingleton<IUpdateAnnouncement, UpdateAnnouncement>();

// The admin pages and the account pages, each in its feature's folder with its own layout.
builder.Services.AddRazorPages(options =>
{
    options.RootDirectory = "/";
    options.Conventions.AuthorizeFolder("/Admin", AdminAuthenticationHandler.PolicyName);
});

builder.Services.AddHttpContextAccessor();

builder.Services.AddScoped<UserLoadingMiddleware>();
builder.Services.AddScoped<ClientBuildMiddleware>();

builder.Services
    .Configure<StorageMaintenanceOptions>(builder.Configuration.GetSection(StorageMaintenanceOptions.SectionName));
builder.Services.AddScoped<IStorageMaintenance, StorageMaintenance>();
builder.Services.AddScoped<IStorageGatekeeper, StorageGatekeeper>();
builder.Services.AddScoped<IStorageAuditor, StorageAuditor>();
builder.Services.AddScoped<IBlobDeleter, BlobDeleter>();
builder.Services.AddScoped<IStagedUploads, StagedUploads>();

builder.Services
    .Configure<StorageStatisticsOptions>(builder.Configuration.GetSection(StorageStatisticsOptions.SectionName));
builder.Services.AddScoped<IStorageStatisticsRecorder, StorageStatisticsRecorder>();

builder.Services
    .AddOptions<ClientDownloadOptions>()
    .Bind(builder.Configuration.GetSection(ClientDownloadOptions.SectionName))
    .Validate(x => x.GithubRepository.Length > 0, $"{ClientDownloadOptions.SectionName}:GithubRepository is required.")
    .ValidateOnStart();

builder.Services.AddModHub(builder.Configuration);

builder.Services
    .Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));
builder.Services.AddScoped<IRetentionSweeper, RetentionSweeper>();
builder.Services.AddScoped<IRetentionUpkeep, RetentionUpkeep>();

// In the application's own database, under a schema of its own. Hangfire manages that schema itself,
// outside the EF migrations, which is why the two never meet. The invisibility timeout slides because
// a ModHub backfill runs for hours: a fixed one hands a job still running to a second worker after
// thirty minutes.
if (!isDescribingOnly)
{
    builder.Services.AddHangfire(config => config
        .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer()
        .UseRecommendedSerializerSettings()
        .UsePostgreSqlStorage(
            options => options.UseNpgsqlConnection(builder.Configuration.GetConnectionString("Database")),
            new PostgreSqlStorageOptions { UseSlidingInvisibilityTimeout = true }));
    builder.Services.AddHangfireServer();
}

builder.Services
    .AddSingleton<ITimeService, TimeService>();

builder.Services
    .AddDbContext<ApplicationDbContext>(options =>
        options.UseNpgsql(builder.Configuration.GetConnectionString("Database")));
builder.Services
    .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<ApplicationDbContext>());

builder.Services.AddStorage(
    builder.Configuration.GetValue<string>("Storage:StorageAccountName")!,
    builder.Configuration.GetValue<string>("Backups:StorageAccountName"));


var app = builder.Build();

// First, so nothing after it can answer with an exception page or a bare status. ApiExceptionHandler
// logs what it handles, so the middleware's own log entry is not written as well.
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    SuppressDiagnosticsCallback = context => context.ExceptionHandledBy is ExceptionHandledType.ExceptionHandlerService
});

// Before anything reads the scheme or the caller's address.
app.UseForwardedHeaders();

var apiVersionSet = app.NewApiVersionSet()
    .HasApiVersion(new ApiVersion(1))
    .Build();


if (builder.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

if (app.Environment.IsDevelopment())
{
    app.UseOpenApi();
    app.UseSwaggerUi(config =>
    {
        config.OAuth2Client = new OAuth2ClientSettings
        {
            ClientId = AccountClients.SwaggerClientId,
            ClientSecret = "",
            UsePkceWithAuthorizationCodeGrant = true
        };
    });
}

// Before authentication, so a client that is the wrong build hears that rather than anything its
// request would have run into on the way.
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api"),
    api => api.UseMiddleware<ClientBuildMiddleware>());


app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

// Only for the API: the account pages sign in with a cookie and answer with pages, not problems.
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api"),
    api => api.UseMiddleware<UserLoadingMiddleware>());

// The 401, 403, 412 and 500 are declared once here rather than in every endpoint's Results<...> union,
// because middleware and ApiExceptionHandler produce them for every endpoint, including the ones that
// return a bare Ok<T> and have no union.
app.MapGroup("api/v{v:apiVersion}")
    .WithApiVersionSet(apiVersionSet)
    .RequireAuthorization()
    .WithMetadata(new ProducesResponseTypeMetadata(
        StatusCodes.Status401Unauthorized,
        typeof(CustomProblemDetails),
        ["application/json"]))
    .WithMetadata(new ProducesResponseTypeMetadata(
        StatusCodes.Status403Forbidden,
        typeof(CustomProblemDetails),
        ["application/json"]))
    .WithMetadata(new ProducesResponseTypeMetadata(
        StatusCodes.Status412PreconditionFailed,
        typeof(CustomProblemDetails),
        ["application/json"]))
    .WithMetadata(new ProducesResponseTypeMetadata(
        StatusCodes.Status500InternalServerError,
        typeof(CustomProblemDetails),
        ["application/json"]))
    .MapAllEndpointsFromAssembly(typeof(Program).Assembly);

app.MapClientDownload();
app.MapHealth();
app.MapUpdateAnnouncement();

app.MapConnect();

app.MapRazorPages();

if (!isDescribingOnly)
{
    // Authorized by the admin policy alone, so the dashboard's own filters are emptied: its default
    // one only lets in requests from the machine itself.
    app.MapHangfireDashboard("/admin/jobs", new DashboardOptions
        {
            Authorization = [],
            AppPath = "/admin",
            DisplayStorageConnectionString = false
        })
        .RequireAuthorization(AdminAuthenticationHandler.PolicyName);
}

if (!app.Services.GetRequiredService<IOptions<AdminOptions>>().Value.IsConfigured)
{
    app.Logger.LogInformation("No admin username, password or port is configured, so the admin pages let nobody in.");
}

if (!app.Services.GetRequiredService<IOptions<DeployOptions>>().Value.IsConfigured)
{
    app.Logger.LogInformation("No deploy token is configured, so CI cannot announce updates to clients.");
}

foreach (var certificate in app.Services.GetRequiredService<TokenCertificateStatus>().ExpiringBy(app.Services.GetRequiredService<ITimeService>().Now()))
{
    app.Logger.LogWarning(
        "The token {Certificate} certificate runs out at {NotAfter:u}. Replace both with scripts/new-token-certificates.ps1.",
        certificate.Name.ToLowerInvariant(),
        certificate.NotAfter);
}


if (!isDescribingOnly)
{
    using (var scope = app.Services.CreateScope())
    {
        // A deployed server's database is migrated by the deploy, before this build is started; see
        // deploy-server in ci.yml.
        if (app.Environment.IsDevelopment())
        {
            scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Database.Migrate();
        }

        await AccountClients.EnsureRegisteredAsync(scope.ServiceProvider, app.Environment, CancellationToken.None);

        // Every container this server writes to, created if it is not there. Not fatal: the API serves
        // every metadata route perfectly well without them, and a storage account that is momentarily
        // unreachable is not a reason to refuse to start. Logged as an error because uploads fail until
        // it succeeds, and a fresh storage account otherwise presents as a feature that silently never
        // works.
        var containers = new (string Name, Func<CancellationToken, Task> Ensure)[]
        {
            ("mod image", scope.ServiceProvider.GetRequiredService<IModImageStorageService>().EnsureContainerExists),
            ("mod", scope.ServiceProvider.GetRequiredService<IModStorageService>().EnsureContainerExists),
            ("savegame", scope.ServiceProvider.GetRequiredService<ISavegameStorageService>().EnsureContainerExists)
        };

        foreach (var (name, ensure) in containers)
        {
            try
            {
                await ensure(CancellationToken.None);
            }
            catch (Exception exception)
            {
                // One failure must not stop the others being tried: they are independent, and a
                // permission problem on one says nothing about the rest.
                app.Logger.LogError(exception, "Could not ensure the {Container} container exists. Uploads of that kind will fail until it does.", name);
            }
        }
    }


    // After the migration, like everything else that reads the database at startup. Registering is
    // idempotent, so a changed time in configuration simply replaces the old one.
    var recurringJobs = app.Services.GetRequiredService<IRecurringJobManager>();

    RetentionJobs.Register(recurringJobs, app.Services.GetRequiredService<IOptions<RetentionOptions>>().Value);
    StorageMaintenanceJob.Register(recurringJobs, app.Services.GetRequiredService<IOptions<StorageMaintenanceOptions>>().Value);
    StorageStatisticsJob.Register(recurringJobs, app.Services.GetRequiredService<IOptions<StorageStatisticsOptions>>().Value);
    TokenPruningJob.Register(recurringJobs);
    UnconfirmedAccountPruningJob.Register(recurringJobs);
    ModHubCrawlJob.Register(recurringJobs, app.Services.GetRequiredService<IOptions<ModHubOptions>>().Value, app.Logger);
}

app.Run();
