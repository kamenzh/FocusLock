using System.Text.Json.Serialization;

namespace Shared;

public static class FamilyRoles
{
    public const string Admin = "Admin";
    public const string Parent = "Parent";
    public const string Locker = "Locker";

    public static readonly IReadOnlyList<string> All = [Admin, Parent, Locker];

    public static bool IsValid(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        (string.Equals(role.Trim(), Admin, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(role.Trim(), Parent, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(role.Trim(), Locker, StringComparison.OrdinalIgnoreCase));

    public static string Normalize(string role)
    {
        var trimmed = role?.Trim() ?? "";
        if (string.Equals(trimmed, Admin, StringComparison.OrdinalIgnoreCase)) return Admin;
        if (string.Equals(trimmed, Parent, StringComparison.OrdinalIgnoreCase)) return Parent;
        if (string.Equals(trimmed, Locker, StringComparison.OrdinalIgnoreCase)) return Locker;
        throw new ArgumentException($"Unsupported family role '{role}'. Expected Admin, Parent, or Locker.", nameof(role));
    }
}

public sealed record FamilyMemberDto(
    string Id,
    string DisplayName,
    string Role,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? LastSeenUtc,
    bool Revoked,
    DateTimeOffset? RevokedUtc);

public sealed record FamilyMemberListResponse(
    IReadOnlyList<FamilyMemberDto> Members,
    bool FamilyPortalEnabled,
    int FamilyHttpsPort,
    string? SuggestedHost);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateFamilyMemberRequest(string DisplayName, string Role);

public sealed record FamilyInviteResponse(
    FamilyMemberDto Member,
    string PairingCode,
    DateTimeOffset ExpiresUtc,
    string PairPath);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PairFamilyDeviceRequest(string PairingCode);

public sealed record PairFamilyDeviceResponse(
    string MemberId,
    string DisplayName,
    string Role,
    string SecretBase64,
    string MachineName);
