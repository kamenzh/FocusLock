using System.Threading.RateLimiting;
using FocusLock.Security;
using LockService;
using LockService.Diagnostics;
using LockService.Policies;
using LockService.Security;
using LockService.WebApp;
using Microsoft.Extensions.Hosting.WindowsServices;
using Shared;

var builder = WebApplication.CreateBuilder(args);
// Insert optional local override after appsettings.{Env}.json but before env vars and CLI args.
var jsonIndex = builder.Configuration.Sources
    .Select((source, index) => (source, index))
    .Where(x => x.source is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource)
    .Select(x => x.index)
    .DefaultIfEmpty(-1)
    .Max();
if (jsonIndex >= 0)
{
    builder.Configuration.Sources.Insert(jsonIndex + 1,
        new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
        {
            Path = "appsettings.Local.json",
            Optional = true,
            ReloadOnChange = false
        });
}

var settings = builder.Configuration.GetSection("Service").Get<ServiceSettings>() ?? new();
var enforcement = builder.Configuration.GetSection("AccountEnforcement").Get<AccountEnforcementSettings>() ?? new();
var authentication = builder.Configuration.GetSection("Authentication").Get<AuthenticationSettings>() ?? new();
var lan = builder.Configuration.GetSection("Lan").Get<LanSecuritySettings>() ?? new();
var targetDashboard = builder.Configuration.GetSection("TargetDashboard").Get<TargetDashboardSettings>() ?? new();

lan.Validate();
targetDashboard.Validate();
var address = settings.Validate(allowExternalTransportOnly: lan.Enabled);
var secretScope = authentication.ResolveScope();

if (builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
    throw new InvalidOperationException("Configure only Service:* and Lan:* endpoints.");

if (OperatingSystem.IsWindows() && settings.NamedPipeEnabled)
{
    NamedPipeAcl.ConfigureNamedPipeTransport(builder, settings);
}

builder.WebHost.ConfigureKestrel(options =>
{
    options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
    options.Limits.MaxConcurrentConnections = 100;
    options.Limits.MaxRequestBodySize = RequestSigning.MaxBodyBytes + 1024;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);

    if (settings.HttpEnabled)
    {
        options.Listen(address, settings.Port);
    }

    if (OperatingSystem.IsWindows() && settings.NamedPipeEnabled)
    {
        NamedPipeAcl.ConfigureNamedPipe(options, settings);
    }

    if (lan.Enabled)
    {
        LanKestrelConfigurator.ConfigureLanEndpoint(options, lan);
    }
});

builder.Services.AddWindowsService(options => options.ServiceName = "FocusLock");
if (WindowsServiceHelpers.IsWindowsService())
{
    StartupDiagnostics.ConfigureWindowsEventLog(builder.Logging);
}
else
{
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole();
}

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(
            new ApiResult(false, "Too many requests. Please slow down and try again."),
            cancellationToken);
    };
    options.AddPolicy(ApiEndpoints.ProtectedApiRateLimitPolicy, httpContext =>
    {
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "named-pipe";
        return RateLimitPartition.GetSlidingWindowLimiter(partitionKey, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        });
    });
    options.AddPolicy(TargetApiEndpoints.TargetApiRateLimitPolicy, httpContext =>
    {
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "local-target";
        return RateLimitPartition.GetSlidingWindowLimiter(partitionKey, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        });
    });
    options.AddPolicy(FamilyApiEndpoints.FamilyPairRateLimitPolicy, httpContext =>
    {
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "pair";
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        });
    });
});

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(enforcement);
builder.Services.AddSingleton(authentication);
builder.Services.AddSingleton(lan);
builder.Services.AddSingleton(targetDashboard);
builder.Services.AddSingleton<IAccountManager>(_ => OperatingSystem.IsWindows()
    ? new WindowsAccountManager(enforcement) : new UnsupportedAccountManager());
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ILockStateStore, JsonLockStateStore>();
builder.Services.AddSingleton<IPolicyStore, JsonPolicyStore>();
builder.Services.AddSingleton<UsageTracker>(services => new UsageTracker(
    services.GetRequiredService<IPolicyStore>(),
    services.GetRequiredService<ILogger<UsageTracker>>()));
builder.Services.AddSingleton<ISessionNotifier, WtsSessionNotifier>();
builder.Services.AddSingleton<ISecurityAudit, FileSecurityAudit>();
builder.Services.AddSingleton<ISecretStore>(_ => new CachingSecretStore(
    new DpapiSecretStore(authentication.SecretFile, secretScope),
    watchedFilePath: authentication.SecretFile));
builder.Services.AddSingleton<IFamilyMemberStore>(services => new FamilyMemberStore(
    services.GetRequiredService<IClock>(),
    Path.Combine(settings.StateDirectory, "family-members.dpapi"),
    secretScope,
    services.GetRequiredService<ILogger<FamilyMemberStore>>()));
builder.Services.AddSingleton<INonceStore>(services => new NonceStore(
    services.GetRequiredService<IClock>(),
    Path.Combine(settings.StateDirectory, "nonce-cache.json"),
    logger: services.GetRequiredService<ILogger<NonceStore>>()));
builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
builder.Services.AddSingleton<LockManager>(services => new LockManager(
    services.GetRequiredService<IClock>(),
    services.GetRequiredService<ILockStateStore>(),
    enforcement,
    services.GetRequiredService<IAccountManager>(),
    services.GetRequiredService<ILogger<LockManager>>(),
    services.GetRequiredService<ISecurityAudit>(),
    policy: null,
    usage: services.GetRequiredService<UsageTracker>(),
    notifier: services.GetRequiredService<ISessionNotifier>(),
    gracePeriodSeconds: settings.GracePeriodSeconds,
    namedPipeEnabled: OperatingSystem.IsWindows() && settings.NamedPipeEnabled,
    lanEnabled: lan.Enabled,
    serviceEnvironment: builder.Environment.EnvironmentName));
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<NonceCleanupWorker>();

var app = builder.Build();
using var stateLease = new StateDirectoryLease(settings, app.Logger);

// Startup diagnostics log non-fatal readiness warnings without blocking expiration or /api/health.
await StartupDiagnostics.RunStartupChecksAsync(
    settings,
    enforcement,
    authentication,
    app.Services.GetRequiredService<ISecretStore>(),
    app.Services.GetRequiredService<IAccountManager>(),
    app.Logger);

// Expiration/recovery and policy loading run even if the authentication key is unavailable. API requests fail closed.
await app.Services.GetRequiredService<LockManager>().InitializeAsync();

app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<AuthenticationMiddleware>();
app.MapFocusLockApi();
app.MapFocusLockTargetApi(targetDashboard);
app.MapFocusLockFamilyApi();
app.MapFocusLockWebApp(lan.WebAppEnabled);
await app.RunAsync();
