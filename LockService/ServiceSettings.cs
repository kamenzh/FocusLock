using System.Net;

namespace LockService;

public sealed class ServiceSettings
{
    public string ListenAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 42831;
    public bool HttpEnabled { get; set; } = true;
    public bool NamedPipeEnabled { get; set; } = true;
    public string NamedPipeName { get; set; } = "FocusLockControl";
    public int GracePeriodSeconds { get; set; } = 0;
    public string GraceWarningTitle { get; set; } = "FocusLock";
    public string GraceWarningMessage { get; set; } = "This account will be locked in {0} seconds. Please save your work now.";
    public string StateDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FocusLock");

    public IPAddress Validate() => Validate(allowExternalTransportOnly: false);

    public IPAddress Validate(bool allowExternalTransportOnly)
    {
        if (!allowExternalTransportOnly && !HttpEnabled && !NamedPipeEnabled)
            throw new InvalidOperationException("At least one local transport (Service:HttpEnabled or Service:NamedPipeEnabled) must be enabled.");
        if (!IPAddress.TryParse(ListenAddress, out var address) || !address.Equals(IPAddress.Loopback))
            throw new InvalidOperationException("Phase 3 Service:ListenAddress must be 127.0.0.1.");
        if (Port is < 1 or > 65535)
            throw new InvalidOperationException("Service:Port must be between 1 and 65535.");
        if (NamedPipeEnabled)
        {
            ValidateNamedPipeName(NamedPipeName);
        }
        else if (!string.IsNullOrEmpty(NamedPipeName))
        {
            ValidateNamedPipeName(NamedPipeName);
        }
        if (GracePeriodSeconds is < 0 or > 600)
            throw new InvalidOperationException("Service:GracePeriodSeconds must be between 0 and 600.");
        StateDirectory = Environment.ExpandEnvironmentVariables(StateDirectory);
        if (!Path.IsPathFullyQualified(StateDirectory))
            throw new InvalidOperationException("Service:StateDirectory must be an absolute path.");
        return address;
    }

    public static void ValidateNamedPipeName(string? pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName) ||
            pipeName != pipeName.Trim() ||
            pipeName.Any(c => c is '\\' or '/' or ':' || char.IsControl(c)))
        {
            throw new InvalidOperationException("Service:NamedPipeName must be a non-empty local pipe name without '\\', '/', or ':'.");
        }
    }
}
