using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace LockService;

/// <summary>Local SAM and local WTS only. All writes revalidate the configured account.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAccountManager(AccountEnforcementSettings settings) : IAccountManager
{
    private const uint AccountDisable = 0x2;
    private const uint LockoutFlag = 0x10; // UF_LOCKOUT: never silently clear an active Windows password-policy lockout.
    private const uint NormalAccount = 0x200;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorWinstationNotFound = 7022;
    private const uint WarningMessageBoxStyle = 0x00040030; // MB_OK | MB_ICONWARNING | MB_TOPMOST
    private const int WtsActive = 0;
    private const int WtsConnected = 1;
    private const int WtsConnectQuery = 2;
    private const int WtsShadow = 3;
    private const int WtsDisconnected = 4;

    private static readonly (string Sid, bool Required)[] PrivilegedGroupSids =
    [
        ("S-1-5-32-544", true),  // BUILTIN\Administrators
        ("S-1-5-32-551", false), // BUILTIN\Backup Operators
        ("S-1-5-32-548", false), // BUILTIN\Account Operators
        ("S-1-5-32-549", false), // BUILTIN\Server Operators
    ];

    public AccountDetails? GetTargetAccount()
    {
        if (!AccountSafety.IsLocalUsername(settings.TargetUsername))
            throw new EnforcementException("Configure an unqualified local TargetUsername first.");
        RejectDomainController();
        var raw = ReadUser();
        if (raw is null) return null;
        using var identity = WindowsIdentity.GetCurrent();
        var serviceSid = identity.User ?? throw new EnforcementException("Cannot determine the service identity SID.");
        var sid = new SecurityIdentifier(raw.Value.Sid);
        var localSid = (SecurityIdentifier)new NTAccount(Environment.MachineName, settings.TargetUsername)
            .Translate(typeof(SecurityIdentifier));
        return new(raw.Value.Name, sid.Value, sid.Equals(localSid) && (raw.Value.Flags & NormalAccount) != 0,
            (raw.Value.Flags & AccountDisable) == 0, IsAdministrator(),
            !AccountSafety.IsOrdinaryAccountSid(sid.Value), sid.Equals(serviceSid));
    }

    public void DisableTarget(string expectedSid) => SetEnabled(expectedSid, enabled: false);
    public void EnableTarget(string expectedSid) => SetEnabled(expectedSid, enabled: true);

    private void SetEnabled(string expectedSid, bool enabled)
    {
        RequireRealEnforcement();
        var account = AccountSafety.Validate(settings, GetTargetAccount(), requireEnabled: !enabled, expectedSid);
        if (account.Enabled == enabled) return; // Idempotent enable.
        // Read flags again to preserve all unrelated flags, and check the SID again before the write.
        var raw = ReadUser() ?? throw new EnforcementException("Target disappeared before account update.");
        if (raw.Sid != expectedSid || (!enabled && (raw.Flags & AccountDisable) != 0))
            throw new EnforcementException("Target identity or enabled state changed before account update.");
        var flags = new Native.UserFlags { Flags = ComputeUpdatedUserFlags(raw.Flags, enabled) };
        Check(Native.NetUserSetInfo(null, settings.TargetUsername, 1008, ref flags, out _), "NetUserSetInfo");
    }

    public static uint ComputeUpdatedUserFlags(uint currentFlags, bool enabled)
    {
        if ((currentFlags & LockoutFlag) != 0)
            throw new EnforcementException(
                "Target account is currently locked out by Windows password policy (UF_LOCKOUT). Resolve the lockout via administrator tools before modifying account state.");
        return enabled ? currentFlags & ~AccountDisable : currentFlags | AccountDisable;
    }

    public IReadOnlyList<AccountSession> GetInteractiveSessions()
    {
        if (!Native.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count))
            throw LastError("WTSEnumerateSessions");
        try
        {
            var sessions = new List<AccountSession>();
            var size = Marshal.SizeOf<Native.SessionInfo>();
            for (var index = 0; index < count; index++)
            {
                var session = Marshal.PtrToStructure<Native.SessionInfo>(IntPtr.Add(buffer, index * size));
                if (session.SessionId <= 0 || !IsEligibleSessionState(session.State)) continue;
                string? sid;
                try { sid = SessionSid(session.SessionId); }
                catch (Exception exception) when (exception is Win32Exception or IdentityNotMappedException) { continue; }
                if (sid is not null) sessions.Add(new(session.SessionId, sid, IsActive: session.State == WtsActive));
            }
            return sessions;
        }
        finally { Native.WTSFreeMemory(buffer); }
    }

    public void LogOffTargetSession(int sessionId, string expectedSid)
    {
        RequireRealEnforcement();
        var account = AccountSafety.Validate(settings, GetTargetAccount(), requireEnabled: false, expectedSid);
        if (account.Enabled) throw new EnforcementException("Refusing logoff: target is not disabled.");
        if (sessionId <= 0) throw new EnforcementException("Refusing logoff: invalid session identifier.");
        // Session IDs can be reused. Resolve identity again immediately before logoff.
        string? currentSid;
        try { currentSid = SessionSid(sessionId); }
        catch (Win32Exception exception) when (exception.NativeErrorCode is ErrorWinstationNotFound or ErrorInvalidParameter)
        {
            return; // Session already ended naturally.
        }
        if (currentSid is null) return; // Session ended or no longer hosts a local user.
        if (!string.Equals(currentSid, expectedSid, StringComparison.Ordinal))
            throw new EnforcementException("Refusing logoff: session no longer belongs to the configured target.");
        if (!Native.WTSLogoffSession(IntPtr.Zero, sessionId, false))
        {
            var error = LastError("WTSLogoffSession");
            if (error.NativeErrorCode is ErrorWinstationNotFound or ErrorInvalidParameter) return;
            throw error;
        }
    }

    public void SendSessionWarning(int sessionId, string expectedSid, string title, string message, int timeoutSeconds)
    {
        RequireRealEnforcement();
        AccountSafety.Validate(settings, GetTargetAccount(), requireEnabled: false, expectedSid);
        if (sessionId <= 0) throw new EnforcementException("Refusing session warning: invalid session identifier.");
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (timeoutSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeout must be non-negative.");

        // Session IDs can be reused. Resolve identity again immediately before sending the warning.
        string? currentSid;
        try { currentSid = SessionSid(sessionId); }
        catch (Win32Exception exception) when (exception.NativeErrorCode is ErrorWinstationNotFound or ErrorInvalidParameter)
        {
            return; // Session already ended naturally.
        }
        if (currentSid is null) return; // Session ended or no longer hosts a local user.
        if (!string.Equals(currentSid, expectedSid, StringComparison.Ordinal))
            throw new EnforcementException("Refusing session warning: session no longer belongs to the configured target.");

        // WTSSendMessageW expects lengths in BYTES (UTF-16 characters * 2).
        var titleBytesLen = checked(title.Length * sizeof(char));
        var messageBytesLen = checked(message.Length * sizeof(char));
        if (!Native.WTSSendMessage(IntPtr.Zero, sessionId, title, titleBytesLen, message, messageBytesLen,
            WarningMessageBoxStyle, timeoutSeconds, out _, wait: false))
        {
            var error = LastError("WTSSendMessage");
            if (error.NativeErrorCode is ErrorWinstationNotFound or ErrorInvalidParameter) return;
            throw error;
        }
    }

    private void RequireRealEnforcement()
    {
        if (!settings.Enabled || settings.DryRun)
            throw new EnforcementException("Account mutation is disabled by configuration.");
    }

    private (string Name, string Sid, uint Flags)? ReadUser()
    {
        var code = Native.NetUserGetInfo(null, settings.TargetUsername, 23, out var buffer);
        try
        {
            if (code == 2221) return null; // NERR_UserNotFound
            Check(code, "NetUserGetInfo");
            var user = Marshal.PtrToStructure<Native.UserInfo23>(buffer);
            return (Marshal.PtrToStringUni(user.Name) ?? "", new SecurityIdentifier(user.Sid).Value, user.Flags);
        }
        finally { if (buffer != IntPtr.Zero) Native.NetApiBufferFree(buffer); }
    }

    private static bool IsEligibleSessionState(int state) =>
        state is WtsActive or WtsConnected or WtsConnectQuery or WtsShadow or WtsDisconnected;

    private bool IsAdministrator()
    {
        // Resolve localized privileged group names from well-known SIDs, never English text.
        var privilegedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sidText, required) in PrivilegedGroupSids)
        {
            try
            {
                var account = (NTAccount)new SecurityIdentifier(sidText).Translate(typeof(NTAccount));
                privilegedNames.Add(account.Value[(account.Value.IndexOf('\\') + 1)..]);
            }
            catch (IdentityNotMappedException) when (!required) { }
        }
        var code = Native.NetUserGetLocalGroups(null, settings.TargetUsername, 0, 1,
            out var buffer, uint.MaxValue, out var read, out var total);
        try
        {
            Check(code, "NetUserGetLocalGroups"); // Includes indirect membership; partial results are refused.
            if (read != total) throw new EnforcementException("Cannot establish complete administrator membership.");
            for (var index = 0; index < read; index++)
            {
                var group = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, checked((int)index * IntPtr.Size)));
                if (group is not null && privilegedNames.Contains(group)) return true;
            }
            return false;
        }
        finally { if (buffer != IntPtr.Zero) Native.NetApiBufferFree(buffer); }
    }

    private static void RejectDomainController()
    {
        var code = Native.NetServerGetInfo(null, 101, out var buffer);
        try
        {
            Check(code, "NetServerGetInfo");
            var server = Marshal.PtrToStructure<Native.ServerInfo101>(buffer);
            if ((server.Type & 0x18) != 0)
                throw new EnforcementException("Domain controllers are unsupported; a local Windows SAM account is required.");
        }
        finally { if (buffer != IntPtr.Zero) Native.NetApiBufferFree(buffer); }
    }

    private static string? SessionSid(int sessionId)
    {
        var username = QuerySessionString(sessionId, 5); // WTSUserName
        if (string.IsNullOrEmpty(username)) return null;
        var domain = QuerySessionString(sessionId, 7); // WTSDomainName
        if (!string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return null;
        return ((SecurityIdentifier)new NTAccount(domain, username).Translate(typeof(SecurityIdentifier))).Value;
    }

    private static string QuerySessionString(int sessionId, int infoClass)
    {
        if (!Native.WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out _))
            throw LastError("WTSQuerySessionInformation");
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { Native.WTSFreeMemory(buffer); }
    }

    private static void Check(uint code, string operation)
    {
        if (code != 0) throw new Win32Exception((int)code, $"{operation} failed (Windows error {code}).");
    }

    private static Win32Exception LastError(string operation) =>
        new(Marshal.GetLastWin32Error(), $"{operation} failed.");

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct UserInfo23 { public IntPtr Name, FullName, Comment; public uint Flags; public IntPtr Sid; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct UserFlags { public uint Flags; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct ServerInfo101
        {
            public uint Platform; public IntPtr Name; public uint Major, Minor, Type; public IntPtr Comment;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct SessionInfo { public int SessionId; public IntPtr StationName; public int State; }

        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint NetUserGetInfo(string? server, string username, uint level, out IntPtr buffer);
        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint NetUserSetInfo(string? server, string username, uint level, ref UserFlags buffer, out uint error);
        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint NetUserGetLocalGroups(string? server, string username, uint level, uint flags,
            out IntPtr buffer, uint preferredLength, out uint read, out uint total);
        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint NetServerGetInfo(string? server, uint level, out IntPtr buffer);
        [DllImport("Netapi32.dll")]
        internal static extern uint NetApiBufferFree(IntPtr buffer);
        [DllImport("Wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr buffer, out int count);
        [DllImport("Wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("Wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WTSLogoffSession(IntPtr server, int session, [MarshalAs(UnmanagedType.Bool)] bool wait);
        [DllImport("Wtsapi32.dll", EntryPoint = "WTSSendMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WTSSendMessage(
            IntPtr server,
            int sessionId,
            string title,
            int titleLengthBytes,
            string message,
            int messageLengthBytes,
            uint style,
            int timeoutSeconds,
            out int response,
            [MarshalAs(UnmanagedType.Bool)] bool wait);
        [DllImport("Wtsapi32.dll")]
        internal static extern void WTSFreeMemory(IntPtr buffer);
    }
}
