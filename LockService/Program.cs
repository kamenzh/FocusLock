using System.Security.Cryptography;
using System.Threading.RateLimiting;
using LockService;
using LockService.Security;
using FocusLock.Security;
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
var address = settings.Validate();
if (builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
    throw new InvalidOperationException("Configure only Service:ListenAddress and Service:Port.");
builder.WebHost.ConfigureKestrel(options =>
{
    options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
    options.Limits.MaxConcurrentConnections = 100;
    options.Limits.MaxRequestBodySize = RequestSigning.MaxBodyBytes + 1024;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
    options.Listen(address, settings.Port);
});
builder.Services.AddWindowsService(options => options.ServiceName = "FocusLock");
if (!WindowsServiceHelpers.IsWindowsService())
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
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetSlidingWindowLimiter(ip, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        });
    });
});
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(enforcement);
builder.Services.AddSingleton<IAccountManager>(_ => OperatingSystem.IsWindows()
    ? new WindowsAccountManager(enforcement) : new UnsupportedAccountManager());
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ILockStateStore, JsonLockStateStore>();
builder.Services.AddSingleton<IRestrictionPolicy, ManualLockPolicy>();
builder.Services.AddSingleton<ISecurityAudit, FileSecurityAudit>();
builder.Services.AddSingleton<ISecretStore>(_ => new CachingSecretStore(
    new DpapiSecretStore(authentication.SecretFile),
    watchedFilePath: authentication.SecretFile));
builder.Services.AddSingleton<INonceStore>(services => new NonceStore(
    services.GetRequiredService<IClock>(),
    Path.Combine(settings.StateDirectory, "nonce-cache.json"),
    logger: services.GetRequiredService<ILogger<NonceStore>>()));
builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
builder.Services.AddSingleton<LockManager>();
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<NonceCleanupWorker>();

var app = builder.Build();
using var stateLease = new StateDirectoryLease(settings);
app.Logger.LogInformation("State directory: {Directory}; enforcement enabled: {Enabled}; DryRun: {DryRun}",
    settings.StateDirectory, enforcement.Enabled, enforcement.DryRun);
try
{
    var startupKey = await app.Services.GetRequiredService<ISecretStore>().ReadAsync();
    CryptographicOperations.ZeroMemory(startupKey);
}
catch (SecretUnavailableException)
{
    app.Logger.LogWarning(
        "Configured authentication secret file at {SecretFile} is missing or unreadable. Protected API endpoints will reject requests until the secret is provisioned.",
        authentication.SecretFile);
}
// Expiration/recovery still runs if the authentication key is unavailable. API requests fail closed.
await app.Services.GetRequiredService<LockManager>().InitializeAsync();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<AuthenticationMiddleware>();
app.MapFocusLockApi();
await app.RunAsync();
