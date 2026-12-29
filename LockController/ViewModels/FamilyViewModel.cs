using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using FocusLock.Client;
using LockController.Services;
using Shared;

namespace LockController.ViewModels;

public sealed class FamilyMemberRowItem
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Role { get; init; } = FamilyRoles.Parent;
    public string RoleBadgeKind { get; init; } = FamilyRoles.Parent;
    public DateTimeOffset CreatedUtc { get; init; }
    public string CreatedDisplay => CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public DateTimeOffset? LastSeenUtc { get; init; }
    public string LastSeenDisplay { get; init; } = "Never";
    public string LastSeenTooltip => LastSeenUtc.HasValue
        ? LastSeenUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        : "Never connected";
    public bool Revoked { get; init; }
    public DateTimeOffset? RevokedUtc { get; init; }
    public string StatusText => Revoked ? "Revoked" : "Active";
    public string StatusBadgeKind => Revoked ? "Revoked" : "Active";
    public bool CanRevoke => !Revoked;
}

public sealed class FamilyViewModel : ObservableObject
{
    public const int DefaultFamilyHttpsPort = 42833;
    public const int MaxDisplayNameLength = 64;

    private readonly Func<IFocusLockClient?> clientProvider;
    private readonly Func<ControllerProfile?> profileProvider;
    private readonly Func<CancellationToken> cancellationTokenProvider;
    private readonly IDialogService dialogService;
    private readonly Action<FocusLockApiException> onApiFailure;
    private readonly Action<Action> dispatchToUi;
    private readonly TimeProvider timeProvider;
    private readonly Func<int> requestVersionProvider;
    private readonly Action<string> copyToClipboard;
    private readonly object loadGate = new();

    private CancellationTokenSource? activeLoadCts;
    private int activeOperations;
    private int generation;
    private int loadSequence;

    private bool hasLoaded;
    private bool isBusy;
    private bool familyPortalEnabled;
    private int familyHttpsPort = DefaultFamilyHttpsPort;
    private string? suggestedHost;
    private string phonePortalUrl = $"https://localhost:{DefaultFamilyHttpsPort}/app";
    private string portalBannerState = "Neutral";
    private string portalBannerTitle = "Family Phone Portal status has not been loaded yet.";
    private string portalBannerSubtitle = "Connect to the FocusLock service to manage paired family members and phones.";

    private string newMemberName = "";
    private string selectedRole = FamilyRoles.Parent;

    private bool hasActiveInvite;
    private string? activeInviteMemberId;
    private string activeInviteMemberName = "";
    private string activeInviteRole = FamilyRoles.Parent;
    private string activePairingCode = "";
    private string activePairingUrl = "";
    private DateTimeOffset? activeInviteExpiresUtc;
    private string activeInviteCountdownText = "";
    private bool isActiveInviteExpired;
    private DrawingImage? activeQrCodeImage;

    private string? statusMessage;
    private bool isStatusError;

    public FamilyViewModel(
        Func<IFocusLockClient?> clientProvider,
        Func<ControllerProfile?> profileProvider,
        Func<CancellationToken> cancellationTokenProvider,
        IDialogService dialogService,
        Action<FocusLockApiException> onApiFailure,
        Action<Action> dispatchToUi,
        TimeProvider? timeProvider = null,
        Func<int>? requestVersionProvider = null,
        Action<string>? copyToClipboard = null)
    {
        this.clientProvider = clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));
        this.profileProvider = profileProvider ?? throw new ArgumentNullException(nameof(profileProvider));
        this.cancellationTokenProvider = cancellationTokenProvider ?? throw new ArgumentNullException(nameof(cancellationTokenProvider));
        this.dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        this.onApiFailure = onApiFailure ?? throw new ArgumentNullException(nameof(onApiFailure));
        this.dispatchToUi = dispatchToUi ?? throw new ArgumentNullException(nameof(dispatchToUi));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.requestVersionProvider = requestVersionProvider ?? (() => 0);
        this.copyToClipboard = copyToClipboard ?? (text => Clipboard.SetText(text));

        RefreshCommand = new AsyncRelayCommand(
            _ => LoadAsync(cancellationTokenProvider()),
            _ => !IsBusy,
            HandleUnexpectedError);
        CreateMemberCommand = new AsyncRelayCommand(
            _ => CreateMemberAsync(cancellationTokenProvider()),
            _ => !IsBusy,
            HandleUnexpectedError);
        ReissueInviteCommand = new AsyncRelayCommand(
            p => ReissueInviteAsync(p as FamilyMemberRowItem, cancellationTokenProvider()),
            p => !IsBusy && p is FamilyMemberRowItem,
            HandleUnexpectedError);
        RevokeMemberCommand = new AsyncRelayCommand(
            p => RevokeMemberAsync(p as FamilyMemberRowItem, cancellationTokenProvider()),
            p => !IsBusy && p is FamilyMemberRowItem { Revoked: false },
            HandleUnexpectedError);

        CopyPhoneAppUrlCommand = new RelayCommand(
            _ => CopyPhoneAppUrl(),
            _ => !string.IsNullOrWhiteSpace(PhonePortalUrl));
        CopyPairingLinkCommand = new RelayCommand(
            _ => CopyPairingLink(),
            _ => HasActiveInvite && !string.IsNullOrWhiteSpace(ActivePairingUrl));
        CopyPairingCodeCommand = new RelayCommand(
            _ => CopyPairingCode(),
            _ => HasActiveInvite && !string.IsNullOrWhiteSpace(ActivePairingCode));
        DismissInviteCommand = new RelayCommand(
            _ => DismissActiveInvite(),
            _ => HasActiveInvite);

        UpdatePortalSummary();
    }

    public IReadOnlyList<string> AvailableRoles { get; } =
    [
        FamilyRoles.Parent,
        FamilyRoles.Locker,
        FamilyRoles.Admin
    ];

    public ObservableCollection<FamilyMemberRowItem> Members { get; } = [];

    public bool HasMembers => Members.Count > 0;
    public int ActiveMemberCount => Members.Count(m => !m.Revoked);
    public int TotalMemberCount => Members.Count;
    public string MemberCountSummary => $"{ActiveMemberCount} active · {TotalMemberCount} total";

    public bool HasLoaded
    {
        get => hasLoaded;
        private set => SetProperty(ref hasLoaded, value);
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
                RaiseCommandStates();
        }
    }

    public bool FamilyPortalEnabled
    {
        get => familyPortalEnabled;
        private set => SetProperty(ref familyPortalEnabled, value);
    }

    public int FamilyHttpsPort
    {
        get => familyHttpsPort;
        private set => SetProperty(ref familyHttpsPort, value);
    }

    public string? SuggestedHost
    {
        get => suggestedHost;
        private set => SetProperty(ref suggestedHost, value);
    }

    public string PhonePortalUrl
    {
        get => phonePortalUrl;
        private set
        {
            if (SetProperty(ref phonePortalUrl, value))
                CopyPhoneAppUrlCommand.RaiseCanExecuteChanged();
        }
    }

    public string PortalBannerState
    {
        get => portalBannerState;
        private set => SetProperty(ref portalBannerState, value);
    }

    public string PortalBannerTitle
    {
        get => portalBannerTitle;
        private set => SetProperty(ref portalBannerTitle, value);
    }

    public string PortalBannerSubtitle
    {
        get => portalBannerSubtitle;
        private set => SetProperty(ref portalBannerSubtitle, value);
    }

    public string NewMemberName
    {
        get => newMemberName;
        set => SetProperty(ref newMemberName, value);
    }

    public string SelectedRole
    {
        get => selectedRole;
        set
        {
            if (SetProperty(ref selectedRole, value))
                OnPropertyChanged(nameof(SelectedRoleDescription));
        }
    }

    public string SelectedRoleDescription => GetRoleDescription(SelectedRole);

    public bool HasActiveInvite
    {
        get => hasActiveInvite;
        private set
        {
            if (SetProperty(ref hasActiveInvite, value))
                RaiseInviteCommands();
        }
    }

    public string ActiveInviteMemberName
    {
        get => activeInviteMemberName;
        private set => SetProperty(ref activeInviteMemberName, value);
    }

    public string ActiveInviteRole
    {
        get => activeInviteRole;
        private set => SetProperty(ref activeInviteRole, value);
    }

    public string ActivePairingCode
    {
        get => activePairingCode;
        private set
        {
            if (SetProperty(ref activePairingCode, value))
                CopyPairingCodeCommand.RaiseCanExecuteChanged();
        }
    }

    public string ActivePairingUrl
    {
        get => activePairingUrl;
        private set
        {
            if (SetProperty(ref activePairingUrl, value))
                CopyPairingLinkCommand.RaiseCanExecuteChanged();
        }
    }

    public DateTimeOffset? ActiveInviteExpiresUtc
    {
        get => activeInviteExpiresUtc;
        private set => SetProperty(ref activeInviteExpiresUtc, value);
    }

    public string ActiveInviteCountdownText
    {
        get => activeInviteCountdownText;
        private set => SetProperty(ref activeInviteCountdownText, value);
    }

    public bool IsActiveInviteExpired
    {
        get => isActiveInviteExpired;
        private set => SetProperty(ref isActiveInviteExpired, value);
    }

    public DrawingImage? ActiveQrCodeImage
    {
        get => activeQrCodeImage;
        private set => SetProperty(ref activeQrCodeImage, value);
    }

    public string? StatusMessage
    {
        get => statusMessage;
        private set
        {
            if (SetProperty(ref statusMessage, value))
                OnPropertyChanged(nameof(ErrorMessage));
        }
    }

    public bool IsStatusError
    {
        get => isStatusError;
        private set
        {
            if (SetProperty(ref isStatusError, value))
                OnPropertyChanged(nameof(ErrorMessage));
        }
    }

    public string? ErrorMessage => IsStatusError ? StatusMessage : null;

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand CreateMemberCommand { get; }
    public AsyncRelayCommand ReissueInviteCommand { get; }
    public AsyncRelayCommand RevokeMemberCommand { get; }
    public RelayCommand CopyPhoneAppUrlCommand { get; }
    public RelayCommand CopyPairingLinkCommand { get; }
    public RelayCommand CopyPairingCodeCommand { get; }
    public RelayCommand DismissInviteCommand { get; }

    public void Reset()
    {
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref loadSequence);
        CancelActiveLoad();

        dispatchToUi(() =>
        {
            HasLoaded = false;
            FamilyPortalEnabled = false;
            FamilyHttpsPort = DefaultFamilyHttpsPort;
            SuggestedHost = null;
            Members.Clear();
            NotifyMembersChanged();
            ClearActiveInviteCore();
            StatusMessage = null;
            IsStatusError = false;
            UpdatePortalSummary();
        });
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var client = clientProvider();
        if (client is null) return;

        var gen = Volatile.Read(ref generation);
        var reqVersion = requestVersionProvider();
        var seq = Interlocked.Increment(ref loadSequence);
        var profileToken = cancellationTokenProvider();

        CancellationTokenSource loadCts;
        CancellationTokenSource? previousLoadCts;
        lock (loadGate)
        {
            previousLoadCts = activeLoadCts;
            loadCts = ct.CanBeCanceled && ct != profileToken
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, profileToken)
                : CancellationTokenSource.CreateLinkedTokenSource(profileToken);
            activeLoadCts = loadCts;
        }

        if (previousLoadCts is not null)
        {
            try { previousLoadCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        BeginOperation();
        try
        {
            var response = await client.GetFamilyMembersAsync(loadCts.Token);
            if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
            dispatchToUi(() =>
            {
                if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
                ApplyListResponse(response);
                StatusMessage = null;
                IsStatusError = false;
            });
        }
        catch (OperationCanceledException) when (loadCts.IsCancellationRequested || !IsCurrentLoad(gen, reqVersion, seq, loadCts)) { }
        catch (ObjectDisposedException) when (!IsCurrent(gen, reqVersion)) { }
        catch (FocusLockApiException ex)
        {
            if (IsCurrentLoad(gen, reqVersion, seq, loadCts))
            {
                dispatchToUi(() =>
                {
                    if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
                    SetFeedback(ex.Message, isError: true);
                    onApiFailure(ex);
                });
            }
        }
        finally
        {
            lock (loadGate)
            {
                if (ReferenceEquals(activeLoadCts, loadCts))
                    activeLoadCts = null;
            }
            loadCts.Dispose();
            EndOperation();
        }
    }

    public async Task CreateMemberAsync(CancellationToken ct = default)
    {
        var client = clientProvider();
        if (client is null)
        {
            SetFeedback("Not connected to service.", isError: true);
            return;
        }

        var trimmedName = NewMemberName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            SetFeedback("Enter a display name for the family member (e.g., Mom, Dad, Sister).", isError: true);
            return;
        }

        if (trimmedName.Length > MaxDisplayNameLength)
        {
            SetFeedback($"Display name must be {MaxDisplayNameLength} characters or fewer.", isError: true);
            return;
        }

        if (!FamilyRoles.IsValid(SelectedRole))
        {
            SetFeedback("Select a valid role (Parent, Locker, or Admin).", isError: true);
            return;
        }

        var normalizedRole = FamilyRoles.Normalize(SelectedRole);
        var gen = Volatile.Read(ref generation);
        var reqVersion = requestVersionProvider();
        var profileToken = cancellationTokenProvider();
        using var linkedCts = ct.CanBeCanceled && ct != profileToken
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, profileToken)
            : null;
        var effectiveCt = linkedCts?.Token ?? profileToken;

        BeginOperation();
        try
        {
            var invite = await client.CreateFamilyMemberAsync(trimmedName, normalizedRole, effectiveCt);
            if (!IsCurrent(gen, reqVersion)) return;

            var pairingUrl = BuildPairingUrl(invite.PairPath);
            var qrImage = QrCodeRenderer.CreateQrImage(pairingUrl);

            dispatchToUi(() =>
            {
                if (!IsCurrent(gen, reqVersion)) return;
                UpsertMember(invite.Member);
                ApplyActiveInvite(invite, pairingUrl, qrImage);
                NewMemberName = "";
                SetFeedback($"Created '{invite.Member.DisplayName}' ({invite.Member.Role}). Scan the QR code to pair their phone.", isError: false);
            });
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested || !IsCurrent(gen, reqVersion)) { }
        catch (ObjectDisposedException) when (!IsCurrent(gen, reqVersion)) { }
        catch (FocusLockApiException ex)
        {
            if (IsCurrent(gen, reqVersion))
            {
                dispatchToUi(() =>
                {
                    if (!IsCurrent(gen, reqVersion)) return;
                    SetFeedback(ex.Message, isError: true);
                    onApiFailure(ex);
                });
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public async Task ReissueInviteAsync(FamilyMemberRowItem? member, CancellationToken ct = default)
    {
        if (member is null || string.IsNullOrWhiteSpace(member.Id))
            return;

        var client = clientProvider();
        if (client is null)
        {
            SetFeedback("Not connected to service.", isError: true);
            return;
        }

        var gen = Volatile.Read(ref generation);
        var reqVersion = requestVersionProvider();
        var profileToken = cancellationTokenProvider();
        using var linkedCts = ct.CanBeCanceled && ct != profileToken
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, profileToken)
            : null;
        var effectiveCt = linkedCts?.Token ?? profileToken;

        BeginOperation();
        try
        {
            var invite = await client.ReissueFamilyInviteAsync(member.Id, effectiveCt);
            if (!IsCurrent(gen, reqVersion)) return;

            var pairingUrl = BuildPairingUrl(invite.PairPath);
            var qrImage = QrCodeRenderer.CreateQrImage(pairingUrl);

            dispatchToUi(() =>
            {
                if (!IsCurrent(gen, reqVersion)) return;
                UpsertMember(invite.Member);
                ApplyActiveInvite(invite, pairingUrl, qrImage);
                SetFeedback($"Re-issued pairing QR for '{invite.Member.DisplayName}'. Previous phone keys were rotated.", isError: false);
            });
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested || !IsCurrent(gen, reqVersion)) { }
        catch (ObjectDisposedException) when (!IsCurrent(gen, reqVersion)) { }
        catch (FocusLockApiException ex)
        {
            if (IsCurrent(gen, reqVersion))
            {
                dispatchToUi(() =>
                {
                    if (!IsCurrent(gen, reqVersion)) return;
                    SetFeedback(ex.Message, isError: true);
                    onApiFailure(ex);
                });
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public async Task RevokeMemberAsync(FamilyMemberRowItem? member, CancellationToken ct = default)
    {
        if (member is null || string.IsNullOrWhiteSpace(member.Id) || member.Revoked)
            return;

        var client = clientProvider();
        if (client is null)
        {
            SetFeedback("Not connected to service.", isError: true);
            return;
        }

        if (!dialogService.ConfirmRevokeFamilyMember(member.DisplayName, member.Role))
            return;

        var gen = Volatile.Read(ref generation);
        var reqVersion = requestVersionProvider();
        var profileToken = cancellationTokenProvider();
        using var linkedCts = ct.CanBeCanceled && ct != profileToken
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, profileToken)
            : null;
        var effectiveCt = linkedCts?.Token ?? profileToken;

        BeginOperation();
        try
        {
            await client.RevokeFamilyMemberAsync(member.Id, effectiveCt);
            if (!IsCurrent(gen, reqVersion)) return;

            var revokedUtc = timeProvider.GetUtcNow();
            dispatchToUi(() =>
            {
                if (!IsCurrent(gen, reqVersion)) return;
                var updatedDto = new FamilyMemberDto(
                    member.Id,
                    member.DisplayName,
                    member.Role,
                    member.CreatedUtc,
                    member.LastSeenUtc,
                    Revoked: true,
                    RevokedUtc: revokedUtc);
                UpsertMember(updatedDto);

                if (string.Equals(activeInviteMemberId, member.Id, StringComparison.Ordinal))
                    ClearActiveInviteCore();

                SetFeedback($"Revoked access for '{member.DisplayName}'.", isError: false);
            });
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested || !IsCurrent(gen, reqVersion)) { }
        catch (ObjectDisposedException) when (!IsCurrent(gen, reqVersion)) { }
        catch (FocusLockApiException ex)
        {
            if (IsCurrent(gen, reqVersion))
            {
                dispatchToUi(() =>
                {
                    if (!IsCurrent(gen, reqVersion)) return;
                    SetFeedback(ex.Message, isError: true);
                    onApiFailure(ex);
                });
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public void DismissActiveInvite()
    {
        ClearActiveInviteCore();
    }

    public void RefreshPortalSummary()
    {
        UpdatePortalSummary();
    }

    public void CopyPhoneAppUrl()
    {
        if (string.IsNullOrWhiteSpace(PhonePortalUrl)) return;
        TryCopyToClipboard(PhonePortalUrl, "Copied Phone App URL to clipboard.");
    }

    public void CopyPairingLink()
    {
        if (!HasActiveInvite || string.IsNullOrWhiteSpace(ActivePairingUrl)) return;
        TryCopyToClipboard(ActivePairingUrl, "Copied pairing link to clipboard.");
    }

    public void CopyPairingCode()
    {
        if (!HasActiveInvite || string.IsNullOrWhiteSpace(ActivePairingCode)) return;
        TryCopyToClipboard(ActivePairingCode, "Copied pairing code to clipboard.");
    }

    public void UpdateInviteCountdownTick()
    {
        if (!HasActiveInvite || !ActiveInviteExpiresUtc.HasValue)
            return;

        var remaining = ActiveInviteExpiresUtc.Value - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            IsActiveInviteExpired = true;
            ActiveInviteCountdownText = "Invite expired — click Re-issue QR to generate a new code";
        }
        else
        {
            IsActiveInviteExpired = false;
            ActiveInviteCountdownText = $"Expires in {TimeFormatting.FormatCountdownCompact(remaining)}";
        }
    }

    public string ResolvePortalHost()
    {
        var profile = profileProvider();
        if (profile is not null &&
            string.Equals(profile.NormalizedTransport, ControllerSettings.TransportLanMtls, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(profile.TargetHostname))
        {
            return profile.TargetHostname.Trim();
        }

        if (!string.IsNullOrWhiteSpace(SuggestedHost))
            return SuggestedHost.Trim();

        return "localhost";
    }

    public string BuildPhonePortalUrl()
    {
        var host = FormatHostForUri(ResolvePortalHost());
        return $"https://{host}:{FamilyHttpsPort}/app";
    }

    public string BuildPairingUrl(string? pairPath)
    {
        if (!string.IsNullOrWhiteSpace(pairPath) &&
            (pairPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             pairPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            return pairPath.Trim();
        }

        var host = FormatHostForUri(ResolvePortalHost());
        var normalizedPath = string.IsNullOrWhiteSpace(pairPath)
            ? "/app"
            : pairPath.StartsWith('/') ? pairPath : "/" + pairPath;
        return $"https://{host}:{FamilyHttpsPort}{normalizedPath}";
    }

    public static string GetRoleDescription(string? role)
    {
        if (string.Equals(role, FamilyRoles.Locker, StringComparison.OrdinalIgnoreCase))
            return "Lock & extend PC only (cannot unlock or change rules)";
        if (string.Equals(role, FamilyRoles.Admin, StringComparison.OrdinalIgnoreCase))
            return "Full control including schedules, quotas & family members";
        return "Lock, extend, unlock, grant bonus time & view audit";
    }

    public static string FormatLastSeen(DateTimeOffset? lastSeenUtc, DateTimeOffset nowUtc)
    {
        if (!lastSeenUtc.HasValue)
            return "Never";

        var elapsed = nowUtc - lastSeenUtc.Value;
        if (elapsed < TimeSpan.FromMinutes(1))
            return "Just now";
        if (elapsed < TimeSpan.FromHours(1))
            return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed < TimeSpan.FromHours(24))
            return $"{(int)elapsed.TotalHours}h ago";
        if (elapsed < TimeSpan.FromDays(7))
            return $"{(int)elapsed.TotalDays}d ago";

        return lastSeenUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private void ApplyListResponse(FamilyMemberListResponse response)
    {
        HasLoaded = true;
        FamilyPortalEnabled = response.FamilyPortalEnabled;
        FamilyHttpsPort = response.FamilyHttpsPort > 0 ? response.FamilyHttpsPort : DefaultFamilyHttpsPort;
        SuggestedHost = string.IsNullOrWhiteSpace(response.SuggestedHost) ? null : response.SuggestedHost.Trim();

        UpdatePortalSummary();

        var now = timeProvider.GetUtcNow();
        Members.Clear();
        var ordered = (response.Members ?? [])
            .OrderBy(m => m.Revoked)
            .ThenByDescending(m => m.CreatedUtc);

        foreach (var member in ordered)
            Members.Add(CreateRow(member, now));

        NotifyMembersChanged();
    }

    private void UpsertMember(FamilyMemberDto dto)
    {
        var now = timeProvider.GetUtcNow();
        var row = CreateRow(dto, now);

        var existingIndex = -1;
        for (var i = 0; i < Members.Count; i++)
        {
            if (string.Equals(Members[i].Id, dto.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex >= 0)
            Members.RemoveAt(existingIndex);

        // Keep active members ahead of revoked members, newest first within each group.
        var insertIndex = 0;
        while (insertIndex < Members.Count)
        {
            var current = Members[insertIndex];
            if (current.Revoked != row.Revoked)
            {
                if (!row.Revoked && current.Revoked)
                    break;
            }
            else if (row.CreatedUtc >= current.CreatedUtc)
            {
                break;
            }
            insertIndex++;
        }

        Members.Insert(insertIndex, row);
        NotifyMembersChanged();
    }

    private FamilyMemberRowItem CreateRow(FamilyMemberDto dto, DateTimeOffset nowUtc)
    {
        var normalizedRole = FamilyRoles.IsValid(dto.Role) ? FamilyRoles.Normalize(dto.Role) : dto.Role;
        return new FamilyMemberRowItem
        {
            Id = dto.Id,
            DisplayName = dto.DisplayName,
            Role = normalizedRole,
            RoleBadgeKind = normalizedRole,
            CreatedUtc = dto.CreatedUtc,
            LastSeenUtc = dto.LastSeenUtc,
            LastSeenDisplay = FormatLastSeen(dto.LastSeenUtc, nowUtc),
            Revoked = dto.Revoked,
            RevokedUtc = dto.RevokedUtc
        };
    }

    private void ApplyActiveInvite(FamilyInviteResponse invite, string pairingUrl, DrawingImage qrImage)
    {
        activeInviteMemberId = invite.Member.Id;
        ActiveInviteMemberName = invite.Member.DisplayName;
        ActiveInviteRole = FamilyRoles.IsValid(invite.Member.Role) ? FamilyRoles.Normalize(invite.Member.Role) : invite.Member.Role;
        ActivePairingCode = invite.PairingCode;
        ActivePairingUrl = pairingUrl;
        ActiveInviteExpiresUtc = invite.ExpiresUtc;
        ActiveQrCodeImage = qrImage;
        HasActiveInvite = true;
        UpdateInviteCountdownTick();
    }

    private void ClearActiveInviteCore()
    {
        activeInviteMemberId = null;
        HasActiveInvite = false;
        ActiveInviteMemberName = "";
        ActiveInviteRole = FamilyRoles.Parent;
        ActivePairingCode = "";
        ActivePairingUrl = "";
        ActiveInviteExpiresUtc = null;
        ActiveInviteCountdownText = "";
        IsActiveInviteExpired = false;
        ActiveQrCodeImage = null;
    }

    private void UpdatePortalSummary()
    {
        PhonePortalUrl = BuildPhonePortalUrl();

        if (!HasLoaded)
        {
            PortalBannerState = "Neutral";
            PortalBannerTitle = "Family Phone Portal status has not been loaded yet.";
            PortalBannerSubtitle = "Connect to the FocusLock service to manage paired family members and phones.";
        }
        else if (FamilyPortalEnabled)
        {
            PortalBannerState = "Active";
            PortalBannerTitle = $"Family Phone Portal active on {PhonePortalUrl}";
            PortalBannerSubtitle = "Phones on your local network can scan a member's QR code or open this URL to pair.";
        }
        else
        {
            PortalBannerState = "Disabled";
            PortalBannerTitle = "Family Phone Portal is disabled on this PC (Lan:FamilyPortalEnabled is off).";
            PortalBannerSubtitle = "Enable Lan:FamilyPortalEnabled in LockService appsettings.json and restart the service so phones can connect.";
        }
    }

    private void TryCopyToClipboard(string text, string successMessage)
    {
        try
        {
            copyToClipboard(text);
            SetFeedback(successMessage, isError: false);
        }
        catch (Exception ex)
        {
            SetFeedback($"Could not copy to clipboard: {ex.Message}", isError: true);
        }
    }

    private void NotifyMembersChanged()
    {
        OnPropertyChanged(nameof(HasMembers));
        OnPropertyChanged(nameof(ActiveMemberCount));
        OnPropertyChanged(nameof(TotalMemberCount));
        OnPropertyChanged(nameof(MemberCountSummary));
        RaiseCommandStates();
    }

    private void BeginOperation()
    {
        Interlocked.Increment(ref activeOperations);
        dispatchToUi(() => IsBusy = Volatile.Read(ref activeOperations) > 0);
    }

    private void EndOperation()
    {
        Interlocked.Decrement(ref activeOperations);
        dispatchToUi(() => IsBusy = Volatile.Read(ref activeOperations) > 0);
    }

    private void CancelActiveLoad()
    {
        CancellationTokenSource? cts;
        lock (loadGate)
        {
            cts = activeLoadCts;
            activeLoadCts = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private bool IsCurrent(int gen, int reqVersion) =>
        gen == Volatile.Read(ref generation) && reqVersion == requestVersionProvider();

    private bool IsCurrentLoad(int gen, int reqVersion, int seq, CancellationTokenSource loadCts) =>
        !loadCts.IsCancellationRequested &&
        seq == Volatile.Read(ref loadSequence) &&
        IsCurrent(gen, reqVersion);

    private void HandleUnexpectedError(Exception ex)
    {
        dispatchToUi(() => SetFeedback($"Unexpected error: {ex.Message}", isError: true));
    }

    private void SetFeedback(string message, bool isError)
    {
        StatusMessage = message;
        IsStatusError = isError;
    }

    private void RaiseCommandStates()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        CreateMemberCommand.RaiseCanExecuteChanged();
        ReissueInviteCommand.RaiseCanExecuteChanged();
        RevokeMemberCommand.RaiseCanExecuteChanged();
    }

    private void RaiseInviteCommands()
    {
        CopyPairingLinkCommand.RaiseCanExecuteChanged();
        CopyPairingCodeCommand.RaiseCanExecuteChanged();
        DismissInviteCommand.RaiseCanExecuteChanged();
    }

    private static string FormatHostForUri(string host)
    {
        var trimmed = host.Trim();
        if (trimmed.Contains(':') && !trimmed.StartsWith('[') && !trimmed.EndsWith(']'))
            return $"[{trimmed}]";
        return trimmed;
    }
}
