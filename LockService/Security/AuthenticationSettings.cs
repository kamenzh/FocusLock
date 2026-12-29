using System.Security.Cryptography;

namespace LockService.Security;

public sealed class AuthenticationSettings
{
    public string SecretFile { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusLock", "Secrets", "service.secret.dpapi");

    public string Scope { get; set; } = "CurrentUser";

    public DataProtectionScope ResolveScope()
    {
        if (string.IsNullOrWhiteSpace(Scope))
            throw new InvalidOperationException("Authentication:Scope must be either 'CurrentUser' or 'LocalMachine'.");

        var normalized = Scope.Trim();
        if (string.Equals(normalized, "CurrentUser", StringComparison.OrdinalIgnoreCase))
            return DataProtectionScope.CurrentUser;
        if (string.Equals(normalized, "LocalMachine", StringComparison.OrdinalIgnoreCase))
            return DataProtectionScope.LocalMachine;

        throw new InvalidOperationException($"Unsupported Authentication:Scope '{Scope}'. Expected 'CurrentUser' or 'LocalMachine'.");
    }
}
