using System.Security.Cryptography;
using System.Security.Principal;
using FocusLock.Security;
using LockService.Security;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace LockService.Diagnostics;

public sealed record StartupDiagnosticReport(
    bool IsWindows,
    bool IsElevated,
    bool IsWindowsService,
    bool HttpEnabled,
    bool NamedPipeEnabled,
    string NamedPipeName,
    bool StateDirectoryRestricted,
    string SecretScope,
    bool SecretAvailable,
    bool EnforcementEnabled,
    bool? TargetAccountValid,
    string TargetAccountStatus);

public static class StartupDiagnostics
{
    public static async Task<StartupDiagnosticReport> RunStartupChecksAsync(
        ServiceSettings settings,
        AccountEnforcementSettings enforcement,
        AuthenticationSettings authentication,
        ISecretStore secretStore,
        IAccountManager accountManager,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(enforcement);
        ArgumentNullException.ThrowIfNull(authentication);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(accountManager);
        ArgumentNullException.ThrowIfNull(logger);

        var isWindows = OperatingSystem.IsWindows();
        var isElevated = CheckIsElevated();
        var isWindowsService = isWindows && WindowsServiceHelpers.IsWindowsService();
        var runtimeMode = isWindowsService ? "WindowsService" : "Console";

        var stateDirectoryRestricted = false;
        if (isWindows)
        {
            stateDirectoryRestricted = DirectoryAclGuard.IsRestrictedToAdminsAndOwner(settings.StateDirectory);
            if (!stateDirectoryRestricted)
            {
                logger.LogWarning(
                    "State directory {StateDirectory} NTFS ACL is not restricted exclusively to SYSTEM, Administrators, and owner.",
                    settings.StateDirectory);
            }
        }

        string secretScope;
        try
        {
            secretScope = authentication.ResolveScope().ToString();
        }
        catch (InvalidOperationException exception)
        {
            secretScope = $"Invalid ({authentication.Scope})";
            logger.LogWarning(exception, "Authentication:Scope configuration is invalid.");
        }

        var secretAvailable = false;
        try
        {
            var startupKey = await secretStore.ReadAsync(cancellationToken);
            try
            {
                secretAvailable = startupKey.Length == 32;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(startupKey);
            }
        }
        catch (SecretUnavailableException)
        {
            logger.LogWarning(
                "Configured authentication secret file at {SecretFile} (scope {Scope}) is missing or unreadable. Protected API endpoints will reject requests until the secret is provisioned.",
                authentication.SecretFile,
                secretScope);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Unexpected error checking authentication secret at {SecretFile}. Protected API endpoints will fail closed.",
                authentication.SecretFile);
        }

        bool? targetAccountValid = null;
        string targetAccountStatus;
        if (!enforcement.Enabled)
        {
            targetAccountStatus = "EnforcementDisabled";
        }
        else
        {
            try
            {
                var account = accountManager.GetTargetAccount();
                var validated = AccountSafety.Validate(enforcement, account, requireEnabled: false);
                targetAccountValid = true;
                targetAccountStatus = validated.Enabled ? "ValidEnabled" : "ValidDisabled";
                logger.LogInformation(
                    "Startup target account check passed (DryRun: {DryRun}, AccountEnabled: {AccountEnabled}).",
                    enforcement.DryRun,
                    validated.Enabled);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                targetAccountValid = false;
                targetAccountStatus = exception.Message;
                logger.LogWarning(
                    "Startup target account validation warning (non-fatal; expiration and /api/health remain active): {Reason}",
                    exception.Message);
            }
        }

        var httpEndpoint = settings.HttpEnabled ? $"http://{settings.ListenAddress}:{settings.Port}" : "disabled";
        var pipeEndpoint = settings.NamedPipeEnabled ? $@"\\.\pipe\{settings.NamedPipeName}" : "disabled";

        logger.LogInformation(
            "FocusLock startup summary | OS: {Os} | Elevated: {Elevated} | Mode: {Mode} | HTTP: {HttpEndpoint} | NamedPipe: {PipeEndpoint} | GraceSeconds: {GraceSeconds} | StateDir: {StateDir} (AclRestricted: {AclRestricted}) | SecretScope: {SecretScope} (Available: {SecretAvailable}) | Enforcement: {EnforcementEnabled} (DryRun: {DryRun}, TargetStatus: {TargetStatus})",
            Environment.OSVersion.VersionString,
            isElevated,
            runtimeMode,
            httpEndpoint,
            pipeEndpoint,
            settings.GracePeriodSeconds,
            settings.StateDirectory,
            stateDirectoryRestricted,
            secretScope,
            secretAvailable,
            enforcement.Enabled,
            enforcement.DryRun,
            targetAccountStatus);

        return new StartupDiagnosticReport(
            isWindows,
            isElevated,
            isWindowsService,
            settings.HttpEnabled,
            settings.NamedPipeEnabled,
            settings.NamedPipeName,
            stateDirectoryRestricted,
            secretScope,
            secretAvailable,
            enforcement.Enabled,
            targetAccountValid,
            targetAccountStatus);
    }

    public static void ConfigureWindowsEventLog(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        if (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService())
        {
            return;
        }

        logging.AddEventLog(settings =>
        {
            settings.SourceName = "FocusLock";
            settings.LogName = "Application";
        });
    }

    private static bool CheckIsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
