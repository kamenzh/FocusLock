using System.Text.Json;
using LockService.Security;

namespace LockService;

// Shared with the administrator recovery script. Prevent two writers/enforcers for one state directory.
public sealed class StateDirectoryLease : IDisposable
{
    private readonly FileStream lease;

    public string LockFilePath { get; }

    public StateDirectoryLease(ServiceSettings settings, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (OperatingSystem.IsWindows())
        {
            DirectoryAclGuard.EnsureRestrictedDirectory(settings.StateDirectory, logger);
        }
        else
        {
            Directory.CreateDirectory(settings.StateDirectory);
        }

        LockFilePath = Path.Combine(settings.StateDirectory, "service.lock");
        lease = new FileStream(LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var diagnostics = JsonSerializer.SerializeToUtf8Bytes(new
            {
                pid = Environment.ProcessId,
                startedUtc = DateTimeOffset.UtcNow,
                machineName = Environment.MachineName
            });
            lease.SetLength(0);
            lease.Seek(0, SeekOrigin.Begin);
            lease.Write(diagnostics, 0, diagnostics.Length);
            lease.Flush(flushToDisk: true);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void Dispose() => lease.Dispose();
}
