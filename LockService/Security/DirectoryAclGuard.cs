using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LockService.Security;

[SupportedOSPlatform("windows")]
public static class DirectoryAclGuard
{
    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier BuiltinAdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static readonly SecurityIdentifier[] ForbiddenBroadSids =
    [
        new(WellKnownSidType.WorldSid, null),             // Everyone (S-1-1-0)
        new(WellKnownSidType.BuiltinUsersSid, null),      // BUILTIN\Users (S-1-5-32-545)
        new(WellKnownSidType.AuthenticatedUserSid, null), // Authenticated Users (S-1-5-11)
        new(WellKnownSidType.InteractiveSid, null),       // INTERACTIVE (S-1-5-4)
        new(WellKnownSidType.NetworkSid, null),           // NETWORK (S-1-5-2)
        new(WellKnownSidType.AnonymousSid, null),         // ANONYMOUS LOGON (S-1-5-7)
        new(WellKnownSidType.BuiltinGuestsSid, null),     // BUILTIN\Guests (S-1-5-32-546)
    ];

    public static void EnsureRestrictedDirectory(string directoryPath, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directoryPath));
        var directoryInfo = Directory.CreateDirectory(fullPath);

        try
        {
            // Modify only the DACL (AccessControlSections.Access) so non-elevated owners can lock down
            // directories they created without requiring SeRestorePrivilege / SeTakeOwnershipPrivilege.
            var security = directoryInfo.GetAccessControl(AccessControlSections.Access);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var existingRules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule existing in existingRules)
            {
                security.RemoveAccessRuleSpecific(existing);
            }

            var allowedSids = GetAllowedSids();
            foreach (var sid in allowedSids)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    sid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            directoryInfo.SetAccessControl(security);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or PrivilegeNotHeldException)
        {
            logger?.LogWarning(
                exception,
                "Unable to harden NTFS ACLs on directory {Directory}. Run elevated or verify ownership if deploying in production.",
                fullPath);
        }
    }

    public static bool IsRestrictedToAdminsAndOwner(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directoryPath));
            if (!Directory.Exists(fullPath)) return false;

            var directoryInfo = new DirectoryInfo(fullPath);
            var trustedSids = new HashSet<SecurityIdentifier>(GetAllowedSids());

            // Verify the directory owner itself is a trusted principal (LocalSystem, BuiltinAdministrators,
            // or the current process user). An untrusted owner can rewrite the DACL via WRITE_DAC.
            var ownerSecurity = directoryInfo.GetAccessControl(AccessControlSections.Owner);
            if (ownerSecurity.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier ownerSid ||
                !IsTrustedPrincipal(ownerSid, trustedSids))
            {
                return false;
            }

            var accessSecurity = directoryInfo.GetAccessControl(AccessControlSections.Access);
            var rules = accessSecurity.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var hasAllowRule = false;
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                hasAllowRule = true;

                if (rule.IdentityReference is not SecurityIdentifier sid) return false;
                if (!IsTrustedPrincipal(sid, trustedSids)) return false;
            }

            return hasAllowRule;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PrivilegeNotHeldException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsTrustedOwner(SecurityIdentifier? ownerSid)
    {
        if (ownerSid is null) return false;
        var trustedSids = new HashSet<SecurityIdentifier>(GetAllowedSids());
        return IsTrustedPrincipal(ownerSid, trustedSids);
    }

    private static bool IsTrustedPrincipal(SecurityIdentifier sid, HashSet<SecurityIdentifier> trustedSids) =>
        !ForbiddenBroadSids.Any(broad => broad.Equals(sid)) && trustedSids.Contains(sid);

    private static List<SecurityIdentifier> GetAllowedSids()
    {
        var result = new List<SecurityIdentifier>(3);
        var seen = new HashSet<SecurityIdentifier>();

        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null && seen.Add(identity.User))
        {
            result.Add(identity.User);
        }

        if (seen.Add(LocalSystemSid))
        {
            result.Add(LocalSystemSid);
        }

        if (seen.Add(BuiltinAdministratorsSid))
        {
            result.Add(BuiltinAdministratorsSid);
        }

        return result;
    }
}
