using Microsoft.AspNetCore.Http;

namespace LockService.Security;

public sealed record FocusLockPrincipal(
    bool IsMasterAdmin,
    string? MemberId,
    string DisplayName,
    string Role);

public sealed class RequiredRolesMetadata
{
    private readonly HashSet<string> allowedRoles;

    public RequiredRolesMetadata(params string[] allowedRoles)
    {
        ArgumentNullException.ThrowIfNull(allowedRoles);
        this.allowedRoles = new HashSet<string>(
            allowedRoles
                .Where(role => !string.IsNullOrWhiteSpace(role))
                .Select(role => role.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlySet<string> AllowedRoles => allowedRoles;

    public bool IsAllowed(FocusLockPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.IsMasterAdmin)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(principal.Role) && allowedRoles.Contains(principal.Role);
    }
}

public static class FocusLockPrincipalHttpContextExtensions
{
    private static readonly object PrincipalItemKey = new();

    public static void SetFocusLockPrincipal(this HttpContext context, FocusLockPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(principal);
        context.Items[PrincipalItemKey] = principal;
    }

    public static FocusLockPrincipal? GetFocusLockPrincipal(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(PrincipalItemKey, out var value) ? value as FocusLockPrincipal : null;
    }
}
