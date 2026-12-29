using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shared;

namespace LockService.Security;

public enum SecurityEvent { LockAccepted, UnlockAccepted, AuthenticationRejected, ReplayRejected, AccountDisabled, AccountEnabled, TimerExpired }

public interface ISecurityAudit
{
    void Record(SecurityEvent kind, string? reasonCode = null);
    AuditLogResponse ReadAndVerify(int maxEntries = 100) => new(true, 0, null, []);
}

public sealed class NullSecurityAudit : ISecurityAudit
{
    public void Record(SecurityEvent kind, string? reasonCode = null) { }
    public AuditLogResponse ReadAndVerify(int maxEntries = 100) => new(true, 0, null, []);
}

public sealed class FileSecurityAudit(IClock clock, ServiceSettings settings, ILogger<FileSecurityAudit> logger) : ISecurityAudit
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const int AuthFailureBurstLimitPerSecond = 20;
    private const string SecurityAuditFileName = "security-audit.jsonl";
    private const string SecurityAuditPreviousFileName = "security-audit.previous.jsonl";
    private const string StateAuditFileName = "state-audit.jsonl";
    private const string StateAuditPreviousFileName = "state-audit.previous.jsonl";

    private readonly object gate = new();
    private readonly string directory = Path.Combine(settings.StateDirectory, "audit");
    private readonly ChainState securityChain = new();
    private readonly ChainState stateChain = new();
    private long currentWindowSecond = long.MinValue;
    private int authFailureWritesInWindow;
    private int suppressedAuthFailures;

    public void Record(SecurityEvent kind, string? reasonCode = null)
    {
        lock (gate)
        {
            try
            {
                var now = clock.UtcNow;
                var nowSecond = now.ToUnixTimeSeconds();
                var isAuthFailure = kind is SecurityEvent.AuthenticationRejected or SecurityEvent.ReplayRejected;

                if (nowSecond != currentWindowSecond)
                {
                    FlushSuppressedSummaryUnlocked(now);
                    currentWindowSecond = nowSecond;
                    authFailureWritesInWindow = 0;
                }

                if (isAuthFailure)
                {
                    if (authFailureWritesInWindow >= AuthFailureBurstLimitPerSecond)
                    {
                        suppressedAuthFailures++;
                        return;
                    }
                    authFailureWritesInWindow++;
                }
                else
                {
                    FlushSuppressedSummaryUnlocked(now);
                }

                AppendChainedEntryUnlocked(SecurityAuditFileName, SecurityAuditPreviousFileName, securityChain, now, kind, reasonCode);

                if (IsStateChangingEvent(kind))
                {
                    AppendChainedEntryUnlocked(StateAuditFileName, StateAuditPreviousFileName, stateChain, now, kind, reasonCode);
                }
            }
            catch (Exception exception)
            {
                // Audit failure must never prevent an already-disabled account from being restored or interrupt enforcement.
                logger.LogError(exception, "Security audit write failed ({ErrorType}); event {Event}. Check audit log and directory permissions", exception.GetType().Name, kind);
            }
        }
    }

    public AuditLogResponse ReadAndVerify(int maxEntries = 100)
    {
        var limit = Math.Clamp(maxEntries, 1, 1000);
        lock (gate)
        {
            var path = Path.Combine(directory, SecurityAuditFileName);
            if (!File.Exists(path))
                return new(true, 0, null, []);

            string[] lines;
            try
            {
                lines = File.ReadAllLines(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Failed to read security audit log at {Path}", path);
                return new(false, 0, 0, []);
            }

            if (lines.Length == 0)
                return new(true, 0, null, []);

            var chainValid = true;
            var verifiedEntries = 0;
            int? brokenAtIndex = null;
            var expectedPreviousHash = GenesisHash;
            var parsedEntries = new List<AuditEntryDto>(lines.Length);

            for (var i = 0; i < lines.Length; i++)
            {
                var expectedSequence = (long)(i + 1);
                if (!TryParseLine(lines[i], out var entry))
                {
                    if (chainValid)
                    {
                        chainValid = false;
                        brokenAtIndex = i;
                    }
                    continue;
                }

                parsedEntries.Add(entry);
                var sequenceOk = entry.Sequence == expectedSequence;
                var prevHashOk = string.Equals(entry.PreviousHash, expectedPreviousHash, StringComparison.Ordinal);
                var hashOk = entry.Sequence is long seq &&
                    entry.PreviousHash is not null &&
                    entry.EntryHash is not null &&
                    string.Equals(
                        entry.EntryHash,
                        ComputeEntryHash(seq, entry.TimestampUtc, entry.Event, entry.ReasonCode, entry.PreviousHash),
                        StringComparison.Ordinal);

                if (sequenceOk && prevHashOk && hashOk)
                {
                    if (chainValid)
                        verifiedEntries++;
                }
                else if (chainValid)
                {
                    chainValid = false;
                    brokenAtIndex = i;
                }

                if (entry.EntryHash is not null)
                    expectedPreviousHash = entry.EntryHash;
            }

            parsedEntries.Reverse();
            IReadOnlyList<AuditEntryDto> recent = parsedEntries.Count > limit
                ? parsedEntries.GetRange(0, limit)
                : parsedEntries;

            return new AuditLogResponse(chainValid, verifiedEntries, brokenAtIndex, recent);
        }
    }

    public static string ComputeEntryHash(long sequence, DateTimeOffset timestampUtc, string eventName, string? reasonCode, string previousHash)
    {
        var payload = FormattableString.Invariant($"{sequence}|{timestampUtc:O}|{eventName}|{reasonCode ?? ""}|{previousHash}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private void FlushSuppressedSummaryUnlocked(DateTimeOffset timestamp)
    {
        if (suppressedAuthFailures <= 0) return;
        var count = suppressedAuthFailures;
        suppressedAuthFailures = 0;
        AppendChainedEntryUnlocked(
            SecurityAuditFileName,
            SecurityAuditPreviousFileName,
            securityChain,
            timestamp,
            SecurityEvent.AuthenticationRejected,
            $"Throttled:{count}");
    }

    private void AppendChainedEntryUnlocked(
        string fileName,
        string previousFileName,
        ChainState chain,
        DateTimeOffset timestampUtc,
        SecurityEvent kind,
        string? reasonCode)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);

        if (File.Exists(path) && new FileInfo(path).Length >= MaxFileBytes)
        {
            File.Move(path, Path.Combine(directory, previousFileName), overwrite: true);
            chain.Reset();
        }
        else if (!chain.Initialized)
        {
            ResumeChainUnlocked(path, chain);
        }

        var nextSequence = chain.Sequence + 1;
        var previousHash = chain.LastHash;
        var eventName = kind.ToString();
        var entryHash = ComputeEntryHash(nextSequence, timestampUtc, eventName, reasonCode, previousHash);
        var line = FormatEntry(timestampUtc, eventName, reasonCode, nextSequence, previousHash, entryHash);

        File.AppendAllText(path, line);
        chain.Sequence = nextSequence;
        chain.LastHash = entryHash;
    }

    private static void ResumeChainUnlocked(string path, ChainState chain)
    {
        chain.Reset();
        if (!File.Exists(path))
            return;

        var lines = File.ReadAllLines(path);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (TryParseLine(lines[i], out var entry) &&
                entry.Sequence is long seq && seq >= 1 &&
                IsHexSha256(entry.EntryHash))
            {
                chain.Sequence = seq;
                chain.LastHash = entry.EntryHash!;
                return;
            }
        }
    }

    private static bool TryParseLine(string line, out AuditEntryDto entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("timestampUtc", out var tsProp) ||
                tsProp.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(tsProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestampUtc))
                return false;
            if (!root.TryGetProperty("event", out var eventProp) || eventProp.ValueKind != JsonValueKind.String)
                return false;
            var eventName = eventProp.GetString();
            if (string.IsNullOrEmpty(eventName))
                return false;

            string? reasonCode = null;
            if (root.TryGetProperty("reasonCode", out var reasonProp))
            {
                if (reasonProp.ValueKind == JsonValueKind.String)
                    reasonCode = reasonProp.GetString();
                else if (reasonProp.ValueKind != JsonValueKind.Null)
                    return false;
            }

            long? sequence = null;
            if (root.TryGetProperty("sequence", out var seqProp))
            {
                if (seqProp.ValueKind != JsonValueKind.Number || !seqProp.TryGetInt64(out var parsedSeq))
                    return false;
                sequence = parsedSeq;
            }

            string? previousHash = null;
            if (root.TryGetProperty("previousHash", out var prevProp))
            {
                if (prevProp.ValueKind == JsonValueKind.String)
                    previousHash = prevProp.GetString();
                else if (prevProp.ValueKind != JsonValueKind.Null)
                    return false;
            }

            string? entryHash = null;
            if (root.TryGetProperty("entryHash", out var hashProp))
            {
                if (hashProp.ValueKind == JsonValueKind.String)
                    entryHash = hashProp.GetString();
                else if (hashProp.ValueKind != JsonValueKind.Null)
                    return false;
            }

            entry = new AuditEntryDto(timestampUtc, eventName, reasonCode, sequence, previousHash, entryHash);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsHexSha256(string? value) =>
        value is not null && value.Length == 64 && value.All(char.IsAsciiHexDigitLower);

    private static string FormatEntry(
        DateTimeOffset timestampUtc,
        string eventName,
        string? reasonCode,
        long sequence,
        string previousHash,
        string entryHash) =>
        JsonSerializer.Serialize(new
        {
            timestampUtc,
            @event = eventName,
            reasonCode,
            sequence,
            previousHash,
            entryHash
        }) + "\n";

    private static bool IsStateChangingEvent(SecurityEvent kind) =>
        kind is SecurityEvent.LockAccepted
            or SecurityEvent.UnlockAccepted
            or SecurityEvent.AccountDisabled
            or SecurityEvent.AccountEnabled
            or SecurityEvent.TimerExpired;

    private sealed class ChainState
    {
        public bool Initialized { get; private set; }
        public long Sequence { get; set; }
        public string LastHash { get; set; } = GenesisHash;

        public void Reset()
        {
            Initialized = true;
            Sequence = 0;
            LastHash = GenesisHash;
        }
    }
}
