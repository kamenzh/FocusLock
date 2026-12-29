using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using FocusLock.Client;
using LockController.Services;
using Shared;

namespace LockController.ViewModels;

public enum ConnectionState
{
    Disconnected,
    Connected,
    AuthError,
    ConfigError
}

public enum LockDisplayState
{
    Unknown,
    Unlocked,
    Locked,
    GraceWarning,
    RecoveryRequired
}

public enum BannerSeverity
{
    None,
    Info,
    Success,
    Warning,
    Error
}

public sealed class MainViewModel : ObservableObject, IAsyncDisposable, IDisposable
{
    private readonly ControllerSettings settings;
    private readonly IFocusLockClientFactory clientFactory;
    private readonly IDialogService dialogService;
    private readonly IThemeService themeService;
    private readonly TimeProvider timeProvider;
    private readonly Action<Action> dispatchToUi;

    private readonly CancellationTokenSource lifetime = new();
    private readonly object sessionGate = new();
    private readonly List<Task> pendingSessionDisposals = [];

    private CancellationTokenSource profileCts;
    private IFocusLockClientSession? currentSession;
    private Task? pollingTask;
    private Task? countdownTask;
    private Task? inFlightCommandTask;
    private int requestVersion;
    private int started;
    private int disposed;

    private LockStatus? lastStatus;
    private DateTimeOffset? targetLockUntilUtc;
    private DateTimeOffset? targetGraceUntilUtc;

    private ControllerProfile? selectedProfile;
    private int selectedTabIndex;
    private bool isDarkTheme;
    private bool minimizeToTrayOnClose;

    private ConnectionState connectionState = ConnectionState.Disconnected;
    private LockDisplayState displayState = LockDisplayState.Unknown;
    private string connectionBadgeText = "Disconnected";
    private string stateBadgeText = "UNKNOWN";
    private string transportBadgeText = "Loopback HTTP";
    private string profileEndpointSummary = "";
    private string machineName = "";
    private string environmentSubtitle = "Awaiting service connection";
    private string enforcementModeBadge = "Unknown";
    private string statusDetailMessage = "Waiting for the FocusLock service…";

    private string countdownLabel = "Time remaining";
    private string remainingText = "00:00:00";
    private string unlockTimeText = "";
    private bool showCountdown;
    private bool showUnlockTimestamp;

    private string customMinutesText = "30";
    private string customExtendMinutesText = "30";
    private bool skipGraceWarning;
    private bool isSubmitting;

    private string? bannerMessage;
    private BannerSeverity bannerSeverity = BannerSeverity.None;
    private bool hasConnectionErrorBanner;
    private string trayTooltipText = "FocusLock — Disconnected";

    public MainViewModel(
        ControllerSettings settings,
        IFocusLockClientFactory clientFactory,
        IDialogService dialogService,
        IThemeService themeService,
        TimeProvider? timeProvider = null,
        Action<Action>? dispatchToUi = null,
        Action<string>? copyToClipboard = null)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        this.dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        this.themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.dispatchToUi = dispatchToUi ?? (action => action());

        minimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        var initialTheme = string.Equals(settings.Theme, "Light", StringComparison.OrdinalIgnoreCase)
            ? AppTheme.Light
            : AppTheme.Dark;
        this.themeService.ApplyTheme(initialTheme);
        isDarkTheme = initialTheme == AppTheme.Dark;

        profileCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);

        Schedule = new ScheduleViewModel(
            GetActiveClient,
            GetProfileCancellationToken,
            HandleSubViewApiFailure,
            this.dispatchToUi,
            GetRequestVersion);
        Quota = new QuotaViewModel(
            GetActiveClient,
            GetProfileCancellationToken,
            HandleSubViewApiFailure,
            () => RefreshStatusAsync(GetProfileCancellationToken()),
            this.dispatchToUi,
            GetRequestVersion);
        Audit = new AuditViewModel(
            GetActiveClient,
            GetProfileCancellationToken,
            HandleSubViewApiFailure,
            this.dispatchToUi,
            GetRequestVersion);
        Family = new FamilyViewModel(
            GetActiveClient,
            () => SelectedProfile,
            GetProfileCancellationToken,
            this.dialogService,
            HandleSubViewApiFailure,
            this.dispatchToUi,
            this.timeProvider,
            GetRequestVersion,
            copyToClipboard);

        SelectPresetCommand = new RelayCommand(SelectPreset);
        LockCommand = new AsyncRelayCommand(_ => LockAsync(), _ => CanLock, HandleUnexpectedError);
        ExtendLockCommand = new AsyncRelayCommand(p => ExtendLockAsync(p), _ => CanExtend, HandleUnexpectedError);
        UnlockCommand = new AsyncRelayCommand(_ => UnlockAsync(), _ => CanUnlock, HandleUnexpectedError);
        GrantQuickBonusCommand = new AsyncRelayCommand(p => GrantQuickBonusAsync(p), _ => IsConnected && !IsSubmitting, HandleUnexpectedError);
        ToggleThemeCommand = new RelayCommand(_ => ToggleTheme());
        DismissBannerCommand = new RelayCommand(_ => ClearBanner());
        RefreshNowCommand = new AsyncRelayCommand(_ => RefreshCurrentTabAsync(), _ => !IsSubmitting, HandleUnexpectedError);

        InitializeProfiles();
    }

    public ScheduleViewModel Schedule { get; }
    public QuotaViewModel Quota { get; }
    public AuditViewModel Audit { get; }
    public FamilyViewModel Family { get; }

    public ObservableCollection<ControllerProfile> Profiles { get; } = [];
    public ObservableCollection<string> ActiveRestrictions { get; } = [];

    public bool HasMultipleProfiles => Profiles.Count > 1;
    public bool HasActiveRestrictions => ActiveRestrictions.Count > 0;

    public bool CanSwitchProfile => !IsSubmitting;

    public ControllerProfile? SelectedProfile
    {
        get => selectedProfile;
        set
        {
            if (value is null || ReferenceEquals(selectedProfile, value)) return;
            if (IsSubmitting)
            {
                OnPropertyChanged();
                return;
            }
            selectedProfile = value;
            OnPropertyChanged();
            SwitchProfile(value);
        }
    }

    public int SelectedTabIndex
    {
        get => selectedTabIndex;
        set
        {
            if (SetProperty(ref selectedTabIndex, value))
                OnTabChanged(value);
        }
    }

    public bool IsDarkTheme
    {
        get => isDarkTheme;
        private set
        {
            if (SetProperty(ref isDarkTheme, value))
                OnPropertyChanged(nameof(ThemeToggleLabel));
        }
    }

    public string ThemeToggleLabel => IsDarkTheme ? "☀ Light" : "🌙 Dark";

    public bool MinimizeToTrayOnClose
    {
        get => minimizeToTrayOnClose;
        set => SetProperty(ref minimizeToTrayOnClose, value);
    }

    public ConnectionState ConnectionState
    {
        get => connectionState;
        private set
        {
            if (SetProperty(ref connectionState, value))
            {
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(ConnectionStateKey));
                RaiseCommandStates();
            }
        }
    }

    public bool IsConnected => ConnectionState == ConnectionState.Connected;
    public string ConnectionStateKey => ConnectionState.ToString();

    public string ConnectionBadgeText
    {
        get => connectionBadgeText;
        private set => SetProperty(ref connectionBadgeText, value);
    }

    public LockDisplayState DisplayState
    {
        get => displayState;
        private set
        {
            if (SetProperty(ref displayState, value))
            {
                OnPropertyChanged(nameof(DisplayStateKey));
                OnPropertyChanged(nameof(IsLocked));
                OnPropertyChanged(nameof(IsGraceWarning));
                OnPropertyChanged(nameof(IsRecoveryRequired));
                OnPropertyChanged(nameof(ShowLockPanel));
                OnPropertyChanged(nameof(ShowExtendPanel));
                RaiseCommandStates();
            }
        }
    }

    public string DisplayStateKey => DisplayState.ToString();
    public bool IsLocked => lastStatus?.Locked == true;
    public bool IsGraceWarning => lastStatus?.GraceWarningActive == true;
    public bool IsRecoveryRequired => lastStatus?.RecoveryRequired == true;
    public bool ShowLockPanel => !IsLocked && !IsGraceWarning && !IsRecoveryRequired;
    public bool ShowExtendPanel => IsConnected && (IsLocked || IsGraceWarning) && !IsRecoveryRequired;
    public bool ShowSkipGraceOption => lastStatus is { ConfiguredGraceSeconds: > 0 };
    public string SkipGraceCheckboxLabel => lastStatus is { ConfiguredGraceSeconds: > 0 }
        ? $"Skip grace warning ({lastStatus.ConfiguredGraceSeconds}s) — lock immediately"
        : "Skip grace warning (immediate)";

    public string StateBadgeText
    {
        get => stateBadgeText;
        private set => SetProperty(ref stateBadgeText, value);
    }

    public string StateText => StateBadgeText;

    public string TransportBadgeText
    {
        get => transportBadgeText;
        private set => SetProperty(ref transportBadgeText, value);
    }

    public string ProfileEndpointSummary
    {
        get => profileEndpointSummary;
        private set => SetProperty(ref profileEndpointSummary, value);
    }

    public string MachineName
    {
        get => machineName;
        private set => SetProperty(ref machineName, value);
    }

    public string EnvironmentSubtitle
    {
        get => environmentSubtitle;
        private set => SetProperty(ref environmentSubtitle, value);
    }

    public string EnforcementModeBadge
    {
        get => enforcementModeBadge;
        private set => SetProperty(ref enforcementModeBadge, value);
    }

    public string StatusDetailMessage
    {
        get => statusDetailMessage;
        private set => SetProperty(ref statusDetailMessage, value);
    }

    public string CountdownLabel
    {
        get => countdownLabel;
        private set => SetProperty(ref countdownLabel, value);
    }

    public string RemainingText
    {
        get => remainingText;
        private set => SetProperty(ref remainingText, value);
    }

    public string UnlockTimeText
    {
        get => unlockTimeText;
        private set => SetProperty(ref unlockTimeText, value);
    }

    public bool ShowCountdown
    {
        get => showCountdown;
        private set => SetProperty(ref showCountdown, value);
    }

    public bool ShowUnlockTimestamp
    {
        get => showUnlockTimestamp;
        private set => SetProperty(ref showUnlockTimestamp, value);
    }

    public string CustomMinutesText
    {
        get => customMinutesText;
        set => SetProperty(ref customMinutesText, value);
    }

    public string CustomExtendMinutesText
    {
        get => customExtendMinutesText;
        set => SetProperty(ref customExtendMinutesText, value);
    }

    public bool SkipGraceWarning
    {
        get => skipGraceWarning;
        set => SetProperty(ref skipGraceWarning, value);
    }

    public bool IsSubmitting
    {
        get => isSubmitting;
        private set
        {
            if (SetProperty(ref isSubmitting, value))
            {
                OnPropertyChanged(nameof(CanSwitchProfile));
                RaiseCommandStates();
            }
        }
    }

    public string? BannerMessage
    {
        get => bannerMessage;
        private set
        {
            if (SetProperty(ref bannerMessage, value))
                OnPropertyChanged(nameof(HasBanner));
        }
    }

    public BannerSeverity BannerSeverity
    {
        get => bannerSeverity;
        private set
        {
            if (SetProperty(ref bannerSeverity, value))
                OnPropertyChanged(nameof(BannerSeverityKey));
        }
    }

    public string BannerSeverityKey => BannerSeverity.ToString();
    public bool HasBanner => !string.IsNullOrWhiteSpace(BannerMessage);

    public string TrayTooltipText
    {
        get => trayTooltipText;
        private set => SetProperty(ref trayTooltipText, value);
    }

    public bool CanLock =>
        IsConnected &&
        !IsSubmitting &&
        !lifetime.IsCancellationRequested &&
        lastStatus is { Locked: false, RecoveryRequired: false, GraceWarningActive: false } &&
        (!lastStatus.EnforcementEnabled || lastStatus.TargetAccountConfigured);

    public bool CanExtend =>
        IsConnected &&
        !IsSubmitting &&
        !lifetime.IsCancellationRequested &&
        lastStatus is { Locked: true, RecoveryRequired: false };

    public bool CanUnlock =>
        IsConnected &&
        !IsSubmitting &&
        !lifetime.IsCancellationRequested &&
        lastStatus is { RecoveryRequired: false } &&
        (lastStatus.Locked || lastStatus.GraceWarningActive);

    public RelayCommand SelectPresetCommand { get; }
    public AsyncRelayCommand LockCommand { get; }
    public AsyncRelayCommand ExtendLockCommand { get; }
    public AsyncRelayCommand UnlockCommand { get; }
    public AsyncRelayCommand GrantQuickBonusCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand DismissBannerCommand { get; }
    public AsyncRelayCommand RefreshNowCommand { get; }

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        pollingTask = RunPollingLoopAsync(lifetime.Token);
        countdownTask = RunCountdownLoopAsync(lifetime.Token);
    }

    public async Task RefreshStatusAsync(CancellationToken ct = default)
    {
        var (client, profileToken) = GetActiveClientAndToken();
        if (client is null) return;

        using var linkedCts = ct.CanBeCanceled && ct != profileToken
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, profileToken)
            : null;
        var effectiveCt = linkedCts?.Token ?? profileToken;
        var version = Volatile.Read(ref requestVersion);
        try
        {
            var status = await client.GetStatusAsync(effectiveCt);
            if (!IsSubmitting && version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (!IsSubmitting && version == Volatile.Read(ref requestVersion))
                        ApplyStatus(status);
                });
            }
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested || version != Volatile.Read(ref requestVersion)) { }
        catch (ObjectDisposedException) when (version != Volatile.Read(ref requestVersion)) { }
        catch (FocusLockApiException ex)
        {
            if (!IsSubmitting && version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (!IsSubmitting && version == Volatile.Read(ref requestVersion))
                        HandlePollFailure(ex);
                });
            }
        }
        catch (Exception ex)
        {
            if (!IsSubmitting && version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (!IsSubmitting && version == Volatile.Read(ref requestVersion))
                        ShowBanner($"Unexpected refresh error: {ex.Message}", BannerSeverity.Error);
                });
            }
        }
    }

    public Task LockAsync()
    {
        if (!int.TryParse(CustomMinutesText?.Trim(), out var minutes) || minutes is < 1 or > 720)
        {
            ShowBanner("Enter a whole number from 1 through 720 minutes.", BannerSeverity.Warning);
            return Task.CompletedTask;
        }

        var snapshot = lastStatus;
        if (snapshot is null || !CanLock)
        {
            ShowBanner("Cannot lock while the service is already locked, disconnected, or unconfigured.", BannerSeverity.Warning);
            return Task.CompletedTask;
        }

        // Ask confirmation BEFORE blocking polling so countdown & background refresh keep ticking live.
        if (!dialogService.ConfirmLock(snapshot, minutes, SkipGraceWarning))
            return Task.CompletedTask;

        return TrackCommandAsync(() => ExecuteClientCommandAsync(
            (client, ct) => client.LockAsync(minutes, SkipGraceWarning, ct),
            successMessage: SkipGraceWarning
                ? $"Immediate lock requested for {TimeFormatting.FormatMinutesCompact(minutes)}."
                : $"Lock started for {TimeFormatting.FormatMinutesCompact(minutes)}."));
    }

    public Task ExtendLockAsync(object? parameter)
    {
        int additionalMinutes;
        if (parameter is int intVal)
        {
            additionalMinutes = intVal;
        }
        else if (parameter is string strVal && int.TryParse(strVal.Trim(), out var parsedParam))
        {
            additionalMinutes = parsedParam;
        }
        else if (int.TryParse(CustomExtendMinutesText?.Trim(), out var customVal))
        {
            additionalMinutes = customVal;
        }
        else
        {
            ShowBanner("Enter an extension duration between 1 and 720 minutes.", BannerSeverity.Warning);
            return Task.CompletedTask;
        }

        if (additionalMinutes is < 1 or > 720)
        {
            ShowBanner("Extension duration must be between 1 and 720 minutes.", BannerSeverity.Warning);
            return Task.CompletedTask;
        }

        if (!CanExtend)
        {
            ShowBanner("Cannot extend when no active lock is running.", BannerSeverity.Warning);
            return Task.CompletedTask;
        }

        return TrackCommandAsync(() => ExecuteClientCommandAsync(
            (client, ct) => client.ExtendLockAsync(additionalMinutes, ct),
            successMessage: $"Extended active lock by +{additionalMinutes} min."));
    }

    public Task UnlockAsync()
    {
        var snapshot = lastStatus;
        if (snapshot is null || !CanUnlock)
            return Task.CompletedTask;

        var targetDisplay = TimeFormatting.FormatUnlockTarget(snapshot);
        if (!dialogService.ConfirmUnlock(targetDisplay))
            return Task.CompletedTask;

        return TrackCommandAsync(() => ExecuteClientCommandAsync(
            (client, ct) => client.UnlockAsync(ct),
            successMessage: "FocusLock unlocked."));
    }

    public void UpdateCountdownTick()
    {
        Family.UpdateInviteCountdownTick();

        var now = timeProvider.GetUtcNow();
        if (lastStatus is null || !IsConnected)
        {
            ShowCountdown = false;
            ShowUnlockTimestamp = false;
            UpdateTrayTooltip();
            return;
        }

        if (lastStatus.GraceWarningActive && targetGraceUntilUtc.HasValue)
        {
            var rem = targetGraceUntilUtc.Value - now;
            if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
            CountdownLabel = "Grace warning remaining";
            RemainingText = TimeFormatting.FormatCountdown(rem);
            ShowCountdown = true;
            ShowUnlockTimestamp = false;
        }
        else if (lastStatus.Locked && targetLockUntilUtc.HasValue)
        {
            var rem = targetLockUntilUtc.Value - now;
            if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
            CountdownLabel = "Time remaining";
            RemainingText = TimeFormatting.FormatCountdown(rem);
            ShowCountdown = true;
            ShowUnlockTimestamp = lastStatus.LockUntilUtc.HasValue;
        }
        else
        {
            ShowCountdown = false;
            ShowUnlockTimestamp = false;
            RemainingText = "00:00:00";
        }

        UpdateTrayTooltip();
    }

    public void ToggleTheme()
    {
        themeService.ToggleTheme();
        IsDarkTheme = themeService.CurrentTheme == AppTheme.Dark;
    }

    public void ClearBanner()
    {
        hasConnectionErrorBanner = false;
        BannerMessage = null;
        BannerSeverity = BannerSeverity.None;
    }

    public void ReportConfigurationError(string message)
    {
        ConnectionState = ConnectionState.ConfigError;
        ConnectionBadgeText = "Config Error";
        DisplayState = LockDisplayState.Unknown;
        StateBadgeText = "UNKNOWN";
        ShowCountdown = false;
        ShowUnlockTimestamp = false;
        StatusDetailMessage = message;
        ShowBanner($"Configuration error: {message}", BannerSeverity.Error);
        UpdateTrayTooltip();
    }

    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        try
        {
            await lifetime.CancelAsync();
        }
        catch (ObjectDisposedException) { }

        var tasks = new List<Task>(4);
        if (pollingTask is not null) tasks.Add(pollingTask);
        if (countdownTask is not null) tasks.Add(countdownTask);
        if (inFlightCommandTask is not null) tasks.Add(inFlightCommandTask);

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
            catch
            {
                // Shutdown must never throw unhandled exceptions.
            }
        }

        await Task.Run(() => DisposeCurrentSession(offUiThread: false));

        Task[] pending;
        lock (sessionGate)
        {
            pending = [.. pendingSessionDisposals];
            pendingSessionDisposals.Clear();
        }

        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Best-effort drain of background session disposals.
            }
        }

        DisposeProfileCts();
        lifetime.Dispose();
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        DisposeCurrentSession(offUiThread: false);
        DisposeProfileCts();
        lifetime.Dispose();
    }

    private void InitializeProfiles()
    {
        try
        {
            settings.Validate();
            var effective = settings.GetEffectiveProfiles();
            foreach (var profile in effective)
                Profiles.Add(profile);
            OnPropertyChanged(nameof(HasMultipleProfiles));

            var active = settings.ResolveActiveProfile(effective);
            selectedProfile = active;
            OnPropertyChanged(nameof(SelectedProfile));
            Family.RefreshPortalSummary();
            ActivateProfileSession(active, disposeOldOffUiThread: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            ConnectionState = ConnectionState.ConfigError;
            ConnectionBadgeText = "Config Error";
            StateBadgeText = "UNKNOWN";
            DisplayState = LockDisplayState.Unknown;
            StatusDetailMessage = ex.Message;
            ShowBanner($"Configuration error: {ex.Message}", BannerSeverity.Error);
            UpdateTrayTooltip();
        }
    }

    private void SwitchProfile(ControllerProfile profile)
    {
        Interlocked.Increment(ref requestVersion);
        RotateProfileCts();
        ResetStatusFields();
        SkipGraceWarning = false;

        Schedule.Reset();
        Quota.Reset();
        Audit.Reset();
        Family.Reset();
        ClearBanner();

        ActivateProfileSession(profile, disposeOldOffUiThread: true);

        if (Volatile.Read(ref started) != 0 && !lifetime.IsCancellationRequested)
        {
            _ = RefreshCurrentTabSafeAsync();
        }
    }

    private void ActivateProfileSession(ControllerProfile profile, bool disposeOldOffUiThread)
    {
        TransportBadgeText = profile.TransportDisplayLabel;
        ProfileEndpointSummary = profile.EndpointSummary;

        DisposeCurrentSession(disposeOldOffUiThread);
        try
        {
            var session = clientFactory.CreateSession(profile);
            lock (sessionGate)
            {
                currentSession = session;
            }
            ConnectionState = ConnectionState.Disconnected;
            ConnectionBadgeText = "Connecting…";
            DisplayState = LockDisplayState.Unknown;
            StateBadgeText = "UNKNOWN";
            ShowCountdown = false;
            ShowUnlockTimestamp = false;
            StatusDetailMessage = $"Connecting to {profile.Name} ({profile.EndpointSummary})…";
            UpdateTrayTooltip();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            ConnectionState = ConnectionState.ConfigError;
            ConnectionBadgeText = "Config Error";
            DisplayState = LockDisplayState.Unknown;
            StateBadgeText = "UNKNOWN";
            ShowCountdown = false;
            ShowUnlockTimestamp = false;
            StatusDetailMessage = ex.Message;
            ShowBanner($"Profile '{profile.Name}' configuration error: {ex.Message}", BannerSeverity.Error);
            UpdateTrayTooltip();
        }
    }

    private void ResetStatusFields()
    {
        lastStatus = null;
        targetLockUntilUtc = null;
        targetGraceUntilUtc = null;
        MachineName = "";
        EnvironmentSubtitle = "Awaiting service connection";
        EnforcementModeBadge = "Unknown";
        UnlockTimeText = "";
        ShowCountdown = false;
        ShowUnlockTimestamp = false;
        RemainingText = "00:00:00";

        if (ActiveRestrictions.Count > 0)
            ActiveRestrictions.Clear();
        OnPropertyChanged(nameof(HasActiveRestrictions));
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(IsGraceWarning));
        OnPropertyChanged(nameof(IsRecoveryRequired));
        OnPropertyChanged(nameof(ShowLockPanel));
        OnPropertyChanged(nameof(ShowExtendPanel));
        OnPropertyChanged(nameof(ShowSkipGraceOption));
        OnPropertyChanged(nameof(SkipGraceCheckboxLabel));
    }

    private void RotateProfileCts()
    {
        CancellationTokenSource oldCts;
        lock (sessionGate)
        {
            oldCts = profileCts;
            profileCts = Volatile.Read(ref disposed) == 0
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)
                : new CancellationTokenSource();
        }

        try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
        oldCts.Dispose();
    }

    private void DisposeProfileCts()
    {
        CancellationTokenSource? cts;
        lock (sessionGate)
        {
            cts = profileCts;
        }
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    private CancellationToken GetProfileCancellationToken()
    {
        lock (sessionGate)
        {
            try
            {
                return profileCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }
    }

    private int GetRequestVersion() => Volatile.Read(ref requestVersion);

    private (IFocusLockClient? Client, CancellationToken ProfileToken) GetActiveClientAndToken()
    {
        lock (sessionGate)
        {
            CancellationToken token;
            try
            {
                token = profileCts.Token;
            }
            catch (ObjectDisposedException)
            {
                token = new CancellationToken(canceled: true);
            }
            return (currentSession?.Client, token);
        }
    }

    private void DisposeCurrentSession(bool offUiThread)
    {
        IFocusLockClientSession? old;
        lock (sessionGate)
        {
            old = currentSession;
            currentSession = null;
        }
        if (old is null) return;

        if (offUiThread)
        {
            var disposeTask = Task.Run(() =>
            {
                try { old.Dispose(); } catch { }
            });
            lock (sessionGate)
            {
                pendingSessionDisposals.RemoveAll(t => t.IsCompleted);
                pendingSessionDisposals.Add(disposeTask);
            }
        }
        else
        {
            try { old.Dispose(); } catch { }
        }
    }

    private IFocusLockClient? GetActiveClient()
    {
        lock (sessionGate)
        {
            return currentSession?.Client;
        }
    }

    private async Task RunPollingLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(settings.PollIntervalSeconds, 1, 60));
        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            do
            {
                if (!IsSubmitting)
                    await RefreshStatusAsync(GetProfileCancellationToken());
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RunCountdownLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                dispatchToUi(UpdateCountdownTick);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private Task TrackCommandAsync(Func<Task> action)
    {
        var task = action();
        inFlightCommandTask = task;
        return task;
    }

    private async Task ExecuteClientCommandAsync(Func<IFocusLockClient, CancellationToken, Task<LockStatus>> command, string successMessage)
    {
        var (client, profileToken) = GetActiveClientAndToken();
        if (client is null || IsSubmitting) return;

        IsSubmitting = true;
        var version = Interlocked.Increment(ref requestVersion);
        try
        {
            var result = await command(client, profileToken);
            if (version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (version != Volatile.Read(ref requestVersion)) return;
                    ApplyStatus(result);
                    ShowBanner(successMessage, BannerSeverity.Success);
                });
            }
        }
        catch (OperationCanceledException) when (profileToken.IsCancellationRequested || version != Volatile.Read(ref requestVersion)) { }
        catch (ObjectDisposedException) when (version != Volatile.Read(ref requestVersion)) { }
        catch (FocusLockApiException ex)
        {
            if (version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (version == Volatile.Read(ref requestVersion))
                        HandleCommandFailure(ex);
                });
            }
        }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (version == Volatile.Read(ref requestVersion))
                        ShowBanner($"Unexpected error: {ex.Message}", BannerSeverity.Error);
                });
            }
        }
        finally
        {
            dispatchToUi(() => IsSubmitting = false);
        }
    }

    private void ApplyStatus(LockStatus status)
    {
        var wasDisconnected = !IsConnected;
        var now = timeProvider.GetUtcNow();
        lastStatus = status;

        ConnectionState = ConnectionState.Connected;
        ConnectionBadgeText = "Connected";
        if (wasDisconnected && hasConnectionErrorBanner)
        {
            ClearBanner();
        }
        MachineName = status.MachineName;

        var envLabel = string.IsNullOrWhiteSpace(status.ServiceEnvironment)
            ? null
            : status.ServiceEnvironment.Trim();
        EnvironmentSubtitle = envLabel is not null
            ? $"{status.MachineName} · {envLabel}"
            : status.MachineName;

        EnforcementModeBadge = !status.EnforcementEnabled
            ? "Timer Only"
            : status.DryRun
                ? (string.IsNullOrWhiteSpace(status.TargetUsername) ? "DryRun" : $"DryRun: {status.TargetUsername}")
                : (string.IsNullOrWhiteSpace(status.TargetUsername) ? "Enforced" : $"Enforced: {status.TargetUsername}");

        if (status.RecoveryRequired)
        {
            DisplayState = LockDisplayState.RecoveryRequired;
            StateBadgeText = "RECOVERY REQUIRED";
        }
        else if (status.GraceWarningActive)
        {
            DisplayState = LockDisplayState.GraceWarning;
            StateBadgeText = "GRACE WARNING";
        }
        else if (status.Locked)
        {
            DisplayState = LockDisplayState.Locked;
            StateBadgeText = "LOCKED";
        }
        else
        {
            DisplayState = LockDisplayState.Unlocked;
            StateBadgeText = "UNLOCKED";
        }

        targetGraceUntilUtc = status.GraceWarningActive
            ? now + TimeSpan.FromSeconds(Math.Max(0, status.GraceRemainingSeconds))
            : null;

        targetLockUntilUtc = status.Locked
            ? (status.LockUntilUtc ?? now + TimeSpan.FromSeconds(Math.Max(0, status.RemainingSeconds)))
            : null;

        UnlockTimeText = status.LockUntilUtc?.ToLocalTime().ToString("f") ?? "";

        StatusDetailMessage = status.EnforcementMessage ?? (!status.EnforcementEnabled
            ? "Timer simulation only. Windows accounts and sessions are unaffected."
            : status.DryRun
                ? "DryRun validation mode. No Windows accounts or sessions will be changed."
                : "Real account enforcement active. Keep an administrator account available for recovery.");

        ActiveRestrictions.Clear();
        if (status.ActiveRestrictions is { Count: > 0 })
        {
            foreach (var r in status.ActiveRestrictions)
            {
                if (!string.IsNullOrWhiteSpace(r))
                    ActiveRestrictions.Add(r);
            }
        }
        else if (!string.IsNullOrWhiteSpace(status.RestrictionSource))
        {
            ActiveRestrictions.Add(status.RestrictionSource);
        }
        OnPropertyChanged(nameof(HasActiveRestrictions));

        Quota.ApplyTodaySummary(status.DailyQuota);

        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(IsGraceWarning));
        OnPropertyChanged(nameof(IsRecoveryRequired));
        OnPropertyChanged(nameof(ShowLockPanel));
        OnPropertyChanged(nameof(ShowExtendPanel));
        OnPropertyChanged(nameof(ShowSkipGraceOption));
        OnPropertyChanged(nameof(SkipGraceCheckboxLabel));

        UpdateCountdownTick();
        RaiseCommandStates();

        if (wasDisconnected && !lifetime.IsCancellationRequested)
        {
            _ = LoadTabIfNeededSafeAsync(SelectedTabIndex);
        }
    }

    private void HandleCommandFailure(FocusLockApiException ex)
    {
        if (ex.Kind == ApiFailureKind.Api)
        {
            // Business-rule HTTP 400/409 error: preserve connection & current lock state/countdown!
            ShowBanner(ex.Message, BannerSeverity.Error);
            return;
        }

        ApplyConnectionLoss(ex, isCommand: true);
    }

    private void HandlePollFailure(FocusLockApiException ex)
    {
        if (ex.Kind == ApiFailureKind.Api && IsConnected)
        {
            ShowBanner(ex.Message, BannerSeverity.Warning);
            return;
        }

        ApplyConnectionLoss(ex, isCommand: false);
    }

    private void HandleSubViewApiFailure(FocusLockApiException ex)
    {
        dispatchToUi(() =>
        {
            if (ex.Kind == ApiFailureKind.Api)
            {
                ShowBanner(ex.Message, BannerSeverity.Error);
            }
            else
            {
                ApplyConnectionLoss(ex, isCommand: false);
            }
        });
    }

    private void ApplyConnectionLoss(FocusLockApiException ex, bool isCommand)
    {
        ResetStatusFields();

        if (ex.Kind == ApiFailureKind.Authentication)
        {
            ConnectionState = ConnectionState.AuthError;
            ConnectionBadgeText = "Auth Error";
        }
        else
        {
            ConnectionState = ConnectionState.Disconnected;
            ConnectionBadgeText = "Disconnected";
        }

        DisplayState = LockDisplayState.Unknown;
        StateBadgeText = "UNKNOWN";
        StatusDetailMessage = ex.Message;

        var bannerText = isCommand && ex.Kind == ApiFailureKind.Unreachable
            ? ex.Message + " A submitted command may have completed; polling will verify the current state."
            : ex.Message;
        ShowBanner(bannerText, BannerSeverity.Error, isConnectionError: true);

        UpdateTrayTooltip();
        RaiseCommandStates();
    }

    private void SelectPreset(object? parameter)
    {
        if (parameter is string s && !string.IsNullOrWhiteSpace(s))
            CustomMinutesText = s.Trim();
        else if (parameter is int i)
            CustomMinutesText = i.ToString();
    }

    private async Task GrantQuickBonusAsync(object? parameter)
    {
        int minutes;
        if (parameter is int i) minutes = i;
        else if (parameter is string s && int.TryParse(s, out var parsed)) minutes = parsed;
        else return;

        await Quota.GrantBonusAsync(minutes, GetProfileCancellationToken());
    }

    private void OnTabChanged(int tabIndex)
    {
        if (!IsConnected || lifetime.IsCancellationRequested) return;
        _ = LoadTabIfNeededSafeAsync(tabIndex);
    }

    private async Task LoadTabIfNeededSafeAsync(int tabIndex)
    {
        var profileToken = GetProfileCancellationToken();
        var version = Volatile.Read(ref requestVersion);
        try
        {
            switch (tabIndex)
            {
                case 1 when !Schedule.HasLoaded:
                    await Schedule.LoadAsync(profileToken);
                    break;
                case 2 when !Quota.HasLoaded:
                    await Quota.LoadAsync(profileToken);
                    break;
                case 3 when !Audit.HasLoaded:
                    await Audit.LoadAsync(profileToken);
                    break;
                case 4 when !Family.HasLoaded:
                    await Family.LoadAsync(profileToken);
                    break;
            }
        }
        catch (OperationCanceledException) when (profileToken.IsCancellationRequested || version != Volatile.Read(ref requestVersion)) { }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (version == Volatile.Read(ref requestVersion))
                        ShowBanner($"Failed to load tab data: {ex.Message}", BannerSeverity.Error);
                });
            }
        }
    }

    private async Task RefreshCurrentTabAsync()
    {
        var profileToken = GetProfileCancellationToken();
        await RefreshStatusAsync(profileToken);
        if (profileToken.IsCancellationRequested) return;
        switch (SelectedTabIndex)
        {
            case 1:
                await Schedule.LoadAsync(profileToken);
                break;
            case 2:
                await Quota.LoadAsync(profileToken);
                break;
            case 3:
                await Audit.LoadAsync(profileToken);
                break;
            case 4:
                await Family.LoadAsync(profileToken);
                break;
        }
    }

    private async Task RefreshCurrentTabSafeAsync()
    {
        var profileToken = GetProfileCancellationToken();
        var version = Volatile.Read(ref requestVersion);
        try
        {
            await RefreshCurrentTabAsync();
        }
        catch (OperationCanceledException) when (profileToken.IsCancellationRequested || version != Volatile.Read(ref requestVersion)) { }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref requestVersion))
            {
                dispatchToUi(() =>
                {
                    if (version == Volatile.Read(ref requestVersion))
                        ShowBanner($"Refresh error: {ex.Message}", BannerSeverity.Error);
                });
            }
        }
    }

    private void ShowBanner(string message, BannerSeverity severity, bool isConnectionError = false)
    {
        hasConnectionErrorBanner = isConnectionError;
        BannerMessage = message;
        BannerSeverity = severity;
    }

    private void HandleUnexpectedError(Exception ex)
    {
        dispatchToUi(() => ShowBanner($"Unexpected error: {ex.Message}", BannerSeverity.Error));
    }

    private void UpdateTrayTooltip()
    {
        var profileSuffix = HasMultipleProfiles && SelectedProfile is not null ? $" [{SelectedProfile.Name}]" : "";
        var text = ConnectionState switch
        {
            ConnectionState.Connected => DisplayState switch
            {
                LockDisplayState.Locked when targetLockUntilUtc.HasValue =>
                    $"FocusLock{profileSuffix} — LOCKED ({TimeFormatting.FormatCountdownCompact(targetLockUntilUtc.Value - timeProvider.GetUtcNow())})",
                LockDisplayState.GraceWarning when targetGraceUntilUtc.HasValue =>
                    $"FocusLock{profileSuffix} — GRACE ({TimeFormatting.FormatCountdownCompact(targetGraceUntilUtc.Value - timeProvider.GetUtcNow())})",
                LockDisplayState.RecoveryRequired => $"FocusLock{profileSuffix} — RECOVERY REQUIRED",
                LockDisplayState.Unlocked => $"FocusLock{profileSuffix} — UNLOCKED",
                _ => $"FocusLock{profileSuffix} — Connected"
            },
            ConnectionState.AuthError => $"FocusLock{profileSuffix} — Auth Error",
            ConnectionState.ConfigError => $"FocusLock{profileSuffix} — Config Error",
            _ => $"FocusLock{profileSuffix} — Disconnected"
        };

        if (text.Length > 63)
            text = text[..62] + "…";
        TrayTooltipText = text;
    }

    private void RaiseCommandStates()
    {
        LockCommand.RaiseCanExecuteChanged();
        ExtendLockCommand.RaiseCanExecuteChanged();
        UnlockCommand.RaiseCanExecuteChanged();
        GrantQuickBonusCommand.RaiseCanExecuteChanged();
        RefreshNowCommand.RaiseCanExecuteChanged();
    }
}
