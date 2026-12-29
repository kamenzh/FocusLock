using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;

namespace LockService.Security;

public interface IFamilyMemberStore
{
    Task<IReadOnlyList<FamilyMemberDto>> ListMembersAsync(CancellationToken ct = default);
    Task<FamilyInviteResponse> CreateMemberAsync(string displayName, string role, CancellationToken ct = default);
    Task<FamilyInviteResponse?> ReissueInviteAsync(string memberId, CancellationToken ct = default);
    Task<bool> RevokeMemberAsync(string memberId, CancellationToken ct = default);
    Task<PairFamilyDeviceResponse?> RedeemPairingCodeAsync(string pairingCode, CancellationToken ct = default);
    Task<(FocusLockPrincipal Principal, byte[] Key)?> TryResolveActiveMemberKeyAsync(string memberId, CancellationToken ct = default);
    Task RecordLastSeenAsync(string memberId, CancellationToken ct = default);
}

public sealed class FamilyMemberStore : IFamilyMemberStore, IDisposable
{
    public const int MaxActiveMembers = 25;
    public const int MaxPendingInvites = 32;
    public const int MaxDisplayNameLength = 32;
    public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(5);

    private const int CurrentSchemaVersion = 1;
    private const long MaxRegistryFileBytes = 1024 * 1024;
    private const string PairingAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 32 chars (5 bits each, no 0/O/1/I)
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("FocusLock.FamilyMembers.v1");
    private static readonly TimeSpan LastSeenPersistDebounce = TimeSpan.FromSeconds(60);
    private static readonly int[] MoveRetryDelaysMs = [25, 50, 100];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IClock clock;
    private readonly string? expandedFilePath;
    private readonly DataProtectionScope scope;
    private readonly ILogger<FamilyMemberStore> logger;
    private readonly SemaphoreSlim gate = new(1, 1);

    private readonly Dictionary<string, MemberRecord> members = new(StringComparer.Ordinal);
    private readonly List<PendingInvite> pendingInvites = [];
    private bool loaded;
    private bool corruptOnLoad;
    private DateTimeOffset? lastSeenPersistedUtc;
    private int disposed;

    public FamilyMemberStore(
        IClock clock,
        string? filePath = null,
        DataProtectionScope scope = DataProtectionScope.CurrentUser,
        ILogger<FamilyMemberStore>? logger = null)
    {
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        expandedFilePath = string.IsNullOrWhiteSpace(filePath)
            ? null
            : Environment.ExpandEnvironmentVariables(filePath.Trim());
        this.scope = scope;
        this.logger = logger ?? NullLogger<FamilyMemberStore>.Instance;
    }

    public async Task<IReadOnlyList<FamilyMemberDto>> ListMembersAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            await EnsureLoadedForManagementAsync(ct);
            return members.Values
                .OrderBy(m => m.Revoked)
                .ThenBy(m => m.CreatedUtc)
                .Select(ToDto)
                .ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<FamilyInviteResponse> CreateMemberAsync(string displayName, string role, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var validatedName = ValidateDisplayName(displayName);
        var normalizedRole = FamilyRoles.Normalize(role);

        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            await EnsureLoadedForManagementAsync(ct);

            if (members.Values.Count(m => !m.Revoked) >= MaxActiveMembers)
            {
                throw new InvalidOperationException(
                    $"Maximum of {MaxActiveMembers} active family members reached. Revoke an unused member first.");
            }

            if (members.Values.Any(m => !m.Revoked &&
                string.Equals(m.DisplayName, validatedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException(
                    $"An active family member named '{validatedName}' already exists.",
                    nameof(displayName));
            }

            var now = clock.UtcNow;
            PruneExpiredInvitesUnlocked(now);
            if (pendingInvites.Count >= MaxPendingInvites)
            {
                throw new InvalidOperationException(
                    "Too many active pairing invites. Wait for existing invites to expire before creating another.");
            }

            var memberId = GenerateMemberId();
            var key = RandomNumberGenerator.GetBytes(32);
            var record = new MemberRecord
            {
                Id = memberId,
                DisplayName = validatedName,
                Role = normalizedRole,
                CreatedUtc = now,
                LastSeenUtc = null,
                Revoked = false,
                RevokedUtc = null,
                Key = key
            };

            members.Add(memberId, record);
            try
            {
                await PersistUnlockedAsync(ct);
            }
            catch
            {
                members.Remove(memberId);
                CryptographicOperations.ZeroMemory(key);
                throw;
            }

            var (code, expiresUtc) = IssueInviteUnlocked(memberId, now);
            return new FamilyInviteResponse(ToDto(record), code, expiresUtc, $"/app?pair={code}");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<FamilyInviteResponse?> ReissueInviteAsync(string memberId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return null;
        }

        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            await EnsureLoadedForManagementAsync(ct);

            if (!members.TryGetValue(memberId, out var record) || record.Revoked)
            {
                return null;
            }

            var now = clock.UtcNow;
            PruneExpiredInvitesUnlocked(now);
            var existingForMember = pendingInvites.Count(i => string.Equals(i.MemberId, memberId, StringComparison.Ordinal));
            if (pendingInvites.Count - existingForMember >= MaxPendingInvites)
            {
                throw new InvalidOperationException(
                    "Too many active pairing invites. Wait for existing invites to expire before issuing another.");
            }

            var oldKey = record.Key;
            var newKey = RandomNumberGenerator.GetBytes(32);
            record.Key = newKey;
            try
            {
                await PersistUnlockedAsync(ct);
            }
            catch
            {
                record.Key = oldKey;
                CryptographicOperations.ZeroMemory(newKey);
                throw;
            }

            if (oldKey is not null)
            {
                CryptographicOperations.ZeroMemory(oldKey);
            }

            pendingInvites.RemoveAll(i => string.Equals(i.MemberId, memberId, StringComparison.Ordinal));
            var (code, expiresUtc) = IssueInviteUnlocked(memberId, now);
            return new FamilyInviteResponse(ToDto(record), code, expiresUtc, $"/app?pair={code}");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> RevokeMemberAsync(string memberId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return false;
        }

        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            await EnsureLoadedForManagementAsync(ct);

            if (!members.TryGetValue(memberId, out var record))
            {
                return false;
            }

            pendingInvites.RemoveAll(i => string.Equals(i.MemberId, memberId, StringComparison.Ordinal));
            if (record.Revoked)
            {
                return true;
            }

            var oldKey = record.Key;
            var now = clock.UtcNow;
            record.Revoked = true;
            record.RevokedUtc = now;
            record.Key = null;

            try
            {
                await PersistUnlockedAsync(ct);
            }
            catch
            {
                record.Revoked = false;
                record.RevokedUtc = null;
                record.Key = oldKey;
                throw;
            }

            if (oldKey is not null)
            {
                CryptographicOperations.ZeroMemory(oldKey);
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PairFamilyDeviceResponse?> RedeemPairingCodeAsync(string pairingCode, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(pairingCode) || pairingCode.Length > 64)
        {
            return null;
        }

        var normalized = pairingCode.Trim().ToUpperInvariant();
        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));

        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            if (!await EnsureLoadedFailClosedAsync(ct))
            {
                return null;
            }

            var now = clock.UtcNow;

            // Scan all pending invites with constant-time hash comparisons before removing/returning.
            PendingInvite? matched = null;
            foreach (var invite in pendingInvites)
            {
                if (CryptographicOperations.FixedTimeEquals(invite.CodeHash, candidateHash))
                {
                    matched = invite;
                }
            }

            PruneExpiredInvitesUnlocked(now);
            if (matched is null)
            {
                return null;
            }

            // Burn atomically so a pairing code can never be used twice.
            pendingInvites.Remove(matched);
            if (now > matched.ExpiresUtc)
            {
                return null;
            }

            if (!members.TryGetValue(matched.MemberId, out var record) ||
                record.Revoked ||
                record.Key is null ||
                record.Key.Length != 32)
            {
                return null;
            }

            return new PairFamilyDeviceResponse(
                record.Id,
                record.DisplayName,
                record.Role,
                Convert.ToBase64String(record.Key),
                Environment.MachineName);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidateHash);
            gate.Release();
        }
    }

    public async Task<(FocusLockPrincipal Principal, byte[] Key)?> TryResolveActiveMemberKeyAsync(
        string memberId,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return null;
        }

        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            if (!await EnsureLoadedFailClosedAsync(ct))
            {
                return null;
            }

            if (!members.TryGetValue(memberId, out var record) ||
                record.Revoked ||
                record.Key is null ||
                record.Key.Length != 32)
            {
                return null;
            }

            var principal = new FocusLockPrincipal(
                IsMasterAdmin: false,
                MemberId: record.Id,
                DisplayName: record.DisplayName,
                Role: record.Role);

            return (principal, record.Key.ToArray());
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RecordLastSeenAsync(string memberId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return;
        }

        await gate.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            if (!await EnsureLoadedFailClosedAsync(ct))
            {
                return;
            }

            if (!members.TryGetValue(memberId, out var record) || record.Revoked)
            {
                return;
            }

            var now = clock.UtcNow;
            var firstSeen = record.LastSeenUtc is null;
            record.LastSeenUtc = now;

            if (expandedFilePath is null)
            {
                return;
            }

            if (firstSeen ||
                lastSeenPersistedUtc is null ||
                (now - lastSeenPersistedUtc.Value) >= LastSeenPersistDebounce)
            {
                try
                {
                    await PersistUnlockedAsync(ct);
                    lastSeenPersistedUtc = now;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    logger.LogWarning(exception, "Failed to persist debounced LastSeenUtc for family member {MemberId}", memberId);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        gate.Wait();
        try
        {
            foreach (var record in members.Values)
            {
                if (record.Key is not null)
                {
                    CryptographicOperations.ZeroMemory(record.Key);
                    record.Key = null;
                }
            }

            members.Clear();
            pendingInvites.Clear();
        }
        finally
        {
            gate.Release();
            gate.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private static string ValidateDisplayName(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            throw new ArgumentException("Display name is required.", nameof(displayName));
        }

        var trimmed = displayName.Trim();
        if (trimmed.Length is < 1 or > MaxDisplayNameLength)
        {
            throw new ArgumentException(
                $"Display name must be between 1 and {MaxDisplayNameLength} characters.",
                nameof(displayName));
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException("Display name cannot contain control characters.", nameof(displayName));
            }
        }

        return trimmed;
    }

    private static string GenerateMemberId() =>
        "fm_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private (string Code, DateTimeOffset ExpiresUtc) IssueInviteUnlocked(string memberId, DateTimeOffset now)
    {
        var code = GeneratePairingCode();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        var expiresUtc = now + PairingCodeLifetime;
        pendingInvites.Add(new PendingInvite(hash, memberId, expiresUtc));
        return (code, expiresUtc);
    }

    private static string GeneratePairingCode()
    {
        Span<char> chars = stackalloc char[12];
        chars[0] = 'F';
        chars[1] = 'L';
        chars[2] = '-';
        for (var i = 0; i < 4; i++)
        {
            chars[3 + i] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];
        }

        chars[7] = '-';
        for (var i = 0; i < 4; i++)
        {
            chars[8 + i] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];
        }

        return new string(chars);
    }

    private void PruneExpiredInvitesUnlocked(DateTimeOffset now)
    {
        pendingInvites.RemoveAll(invite => now > invite.ExpiresUtc);
    }

    private async Task EnsureLoadedForManagementAsync(CancellationToken ct)
    {
        if (!await EnsureLoadedFailClosedAsync(ct))
        {
            throw new IOException("Family member registry could not be loaded or is corrupt.");
        }
    }

    private async Task<bool> EnsureLoadedFailClosedAsync(CancellationToken ct)
    {
        if (loaded)
        {
            return !corruptOnLoad;
        }

        if (expandedFilePath is null)
        {
            loaded = true;
            return true;
        }

        byte[]? plaintext = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("DPAPI-encrypted family member storage requires Windows.");
            }

            if (!Path.IsPathFullyQualified(expandedFilePath))
            {
                throw new InvalidOperationException("Family member registry path must be an absolute path.");
            }

            byte[] encryptedBytes;
            await using (var stream = File.OpenRead(expandedFilePath))
            {
                if (stream.Length is < 1 or > MaxRegistryFileBytes)
                {
                    throw new JsonException("Family member registry file size is out of bounds.");
                }

                encryptedBytes = new byte[checked((int)stream.Length)];
                await stream.ReadExactlyAsync(encryptedBytes, ct);
            }

            plaintext = ProtectedData.Unprotect(encryptedBytes, DpapiEntropy, scope);
            var document = JsonSerializer.Deserialize<StoredRegistryDocument>(plaintext, JsonOptions);
            if (document is null || document.SchemaVersion != CurrentSchemaVersion || document.Members is null)
            {
                throw new JsonException("Family member registry schema is invalid.");
            }

            members.Clear();
            foreach (var item in document.Members)
            {
                if (string.IsNullOrWhiteSpace(item.Id) ||
                    string.IsNullOrWhiteSpace(item.DisplayName) ||
                    !FamilyRoles.IsValid(item.Role))
                {
                    throw new JsonException("Family member registry contains an invalid member entry.");
                }

                byte[]? key = null;
                if (!item.Revoked)
                {
                    if (string.IsNullOrWhiteSpace(item.KeyBase64))
                    {
                        throw new JsonException("Active family member is missing key material.");
                    }

                    key = Convert.FromBase64String(item.KeyBase64);
                    if (key.Length != 32)
                    {
                        CryptographicOperations.ZeroMemory(key);
                        throw new JsonException("Active family member key must be 256 bits.");
                    }
                }

                members[item.Id] = new MemberRecord
                {
                    Id = item.Id,
                    DisplayName = item.DisplayName,
                    Role = FamilyRoles.Normalize(item.Role),
                    CreatedUtc = item.CreatedUtc,
                    LastSeenUtc = item.LastSeenUtc,
                    Revoked = item.Revoked,
                    RevokedUtc = item.RevokedUtc,
                    Key = key
                };
            }

            loaded = true;
            return true;
        }
        catch (FileNotFoundException)
        {
            loaded = true;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            loaded = true;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or CryptographicException or FormatException)
        {
            loaded = true;
            corruptOnLoad = true;
            logger.LogError(exception, "Family member registry at {Path} is corrupt or undecryptable; failing closed", expandedFilePath);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Transient error loading family member registry at {Path}", expandedFilePath);
            return false;
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private async Task PersistUnlockedAsync(CancellationToken ct)
    {
        if (expandedFilePath is null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI-encrypted family member storage requires Windows.");
        }

        if (!Path.IsPathFullyQualified(expandedFilePath))
        {
            throw new InvalidOperationException("Family member registry path must be an absolute path.");
        }

        var document = new StoredRegistryDocument(
            CurrentSchemaVersion,
            members.Values
                .OrderBy(m => m.CreatedUtc)
                .Select(m => new StoredMemberRecord(
                    m.Id,
                    m.DisplayName,
                    m.Role,
                    m.CreatedUtc,
                    m.LastSeenUtc,
                    m.Revoked,
                    m.RevokedUtc,
                    m.Revoked || m.Key is null ? null : Convert.ToBase64String(m.Key)))
                .ToArray());

        byte[]? plainBytes = null;
        byte[] protectedBytes;
        try
        {
            plainBytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            protectedBytes = ProtectedData.Protect(plainBytes, DpapiEntropy, scope);
        }
        finally
        {
            if (plainBytes is not null)
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        var directory = Path.GetDirectoryName(expandedFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{expandedFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(protectedBytes, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, expandedFilePath, overwrite: true);
                    break;
                }
                catch (Exception exception) when (attempt < MoveRetryDelaysMs.Length &&
                    exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(
                        exception,
                        "Transient error replacing family member registry at {Path} (attempt {Attempt}/{Max}); retrying",
                        expandedFilePath,
                        attempt + 1,
                        MoveRetryDelaysMs.Length + 1);
                    await Task.Delay(MoveRetryDelaysMs[attempt], ct);
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(cleanupError, "Unable to delete temporary family registry file {Path}", tempPath);
                }
            }
        }
    }

    private static FamilyMemberDto ToDto(MemberRecord record) =>
        new(
            record.Id,
            record.DisplayName,
            record.Role,
            record.CreatedUtc,
            record.LastSeenUtc,
            record.Revoked,
            record.RevokedUtc);

    private sealed class MemberRecord
    {
        public required string Id { get; init; }
        public required string DisplayName { get; init; }
        public required string Role { get; init; }
        public required DateTimeOffset CreatedUtc { get; init; }
        public DateTimeOffset? LastSeenUtc { get; set; }
        public bool Revoked { get; set; }
        public DateTimeOffset? RevokedUtc { get; set; }
        public byte[]? Key { get; set; }
    }

    private sealed record PendingInvite(byte[] CodeHash, string MemberId, DateTimeOffset ExpiresUtc);

    private sealed record StoredRegistryDocument(int SchemaVersion, StoredMemberRecord[] Members);

    private sealed record StoredMemberRecord(
        string Id,
        string DisplayName,
        string Role,
        DateTimeOffset CreatedUtc,
        DateTimeOffset? LastSeenUtc,
        bool Revoked,
        DateTimeOffset? RevokedUtc,
        string? KeyBase64);
}
