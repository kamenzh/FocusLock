using System.Collections.ObjectModel;
using System.Globalization;
using FocusLock.Client;
using Shared;

namespace LockController.ViewModels;

public sealed class ScheduleWindowItem(DayOfWeek day, string startTime, string endTime)
{
    public DayOfWeek Day { get; } = day;
    public string DayDisplay => Day.ToString();
    public string StartTime { get; } = startTime;
    public string EndTime { get; } = endTime;
    public string RangeDisplay => $"{StartTime} – {EndTime}";
    public bool CrossesMidnight =>
        TimeOnly.TryParseExact(StartTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) &&
        TimeOnly.TryParseExact(EndTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) &&
        e < s;

    public ScheduleWindow ToDto() => new(Day, StartTime, EndTime);
}

public sealed class ScheduleViewModel : ObservableObject
{
    private readonly Func<IFocusLockClient?> clientProvider;
    private readonly Func<CancellationToken> cancellationTokenProvider;
    private readonly Action<FocusLockApiException> onApiFailure;
    private readonly Action<Action> dispatchToUi;
    private readonly Func<int> requestVersionProvider;
    private readonly object loadGate = new();

    private CancellationTokenSource? activeLoadCts;
    private int activeOperations;
    private int generation;
    private int loadSequence;

    private bool enabled;
    private string timeZoneId = TimeZoneInfo.Local.Id;
    private DayOfWeek newWindowDay = DayOfWeek.Monday;
    private string newWindowStart = "21:30";
    private string newWindowEnd = "07:00";
    private bool isBusy;
    private bool hasLoaded;
    private bool hasUnsavedChanges;
    private string? statusMessage;
    private bool isStatusError;

    public ScheduleViewModel(
        Func<IFocusLockClient?> clientProvider,
        Func<CancellationToken> cancellationTokenProvider,
        Action<FocusLockApiException> onApiFailure,
        Action<Action> dispatchToUi,
        Func<int>? requestVersionProvider = null)
    {
        this.clientProvider = clientProvider;
        this.cancellationTokenProvider = cancellationTokenProvider;
        this.onApiFailure = onApiFailure;
        this.dispatchToUi = dispatchToUi;
        this.requestVersionProvider = requestVersionProvider ?? (() => 0);

        AddWindowCommand = new RelayCommand(_ => AddWindow());
        RemoveWindowCommand = new RelayCommand(p => RemoveWindow(p as ScheduleWindowItem));
        ApplyWeeknightsPresetCommand = new RelayCommand(_ => ApplyWeeknightsPreset());
        ClearWindowsCommand = new RelayCommand(_ => ClearWindows(), _ => Windows.Count > 0);
        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(cancellationTokenProvider()), _ => !IsBusy, HandleUnexpectedError);
        SaveCommand = new AsyncRelayCommand(_ => SaveAsync(cancellationTokenProvider()), _ => !IsBusy, HandleUnexpectedError);
    }

    public IReadOnlyList<DayOfWeek> DaysOfWeek { get; } =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
        DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    ];

    public ObservableCollection<ScheduleWindowItem> Windows { get; } = [];

    public bool Enabled
    {
        get => enabled;
        set
        {
            if (SetProperty(ref enabled, value))
                HasUnsavedChanges = true;
        }
    }

    public string TimeZoneId
    {
        get => timeZoneId;
        set
        {
            if (SetProperty(ref timeZoneId, value))
                HasUnsavedChanges = true;
        }
    }

    public DayOfWeek NewWindowDay
    {
        get => newWindowDay;
        set => SetProperty(ref newWindowDay, value);
    }

    public string NewWindowStart
    {
        get => newWindowStart;
        set => SetProperty(ref newWindowStart, value);
    }

    public string NewWindowEnd
    {
        get => newWindowEnd;
        set => SetProperty(ref newWindowEnd, value);
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                SaveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasLoaded
    {
        get => hasLoaded;
        private set => SetProperty(ref hasLoaded, value);
    }

    public bool HasUnsavedChanges
    {
        get => hasUnsavedChanges;
        private set => SetProperty(ref hasUnsavedChanges, value);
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

    public bool HasWindows => Windows.Count > 0;

    public RelayCommand AddWindowCommand { get; }
    public RelayCommand RemoveWindowCommand { get; }
    public RelayCommand ApplyWeeknightsPresetCommand { get; }
    public RelayCommand ClearWindowsCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }

    public void Reset()
    {
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref loadSequence);
        CancelActiveLoad();

        dispatchToUi(() =>
        {
            HasLoaded = false;
            HasUnsavedChanges = false;
            StatusMessage = null;
            IsStatusError = false;
            Windows.Clear();
            OnPropertyChanged(nameof(HasWindows));
            ClearWindowsCommand.RaiseCanExecuteChanged();
        });
    }

    public bool AddWindow()
    {
        var start = (NewWindowStart ?? string.Empty).Trim();
        var end = (NewWindowEnd ?? string.Empty).Trim();
        if (!IsValidTime(start) || !IsValidTime(end))
        {
            SetFeedback("Enter Start and End times in 24-hour HH:mm format (e.g., 21:30 and 07:00).", isError: true);
            return false;
        }
        if (string.Equals(start, end, StringComparison.Ordinal))
        {
            SetFeedback("Start time and End time cannot be identical.", isError: true);
            return false;
        }
        if (Windows.Any(w => w.Day == NewWindowDay && w.StartTime == start && w.EndTime == end))
        {
            SetFeedback($"Window {NewWindowDay} {start}–{end} already exists.", isError: true);
            return false;
        }

        Windows.Add(new ScheduleWindowItem(NewWindowDay, start, end));
        SortWindows();
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasWindows));
        ClearWindowsCommand.RaiseCanExecuteChanged();
        SetFeedback($"Added {NewWindowDay} {start} – {end}. Click Save Schedule to apply.", isError: false);
        return true;
    }

    public void RemoveWindow(ScheduleWindowItem? item)
    {
        if (item is null) return;
        if (Windows.Remove(item))
        {
            HasUnsavedChanges = true;
            OnPropertyChanged(nameof(HasWindows));
            ClearWindowsCommand.RaiseCanExecuteChanged();
            SetFeedback($"Removed {item.DayDisplay} {item.RangeDisplay}. Click Save Schedule to apply.", isError: false);
        }
    }

    public void ApplyWeeknightsPreset()
    {
        DayOfWeek[] weeknights = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
        var added = 0;
        foreach (var day in weeknights)
        {
            if (!Windows.Any(w => w.Day == day && w.StartTime == "21:30" && w.EndTime == "07:00"))
            {
                Windows.Add(new ScheduleWindowItem(day, "21:30", "07:00"));
                added++;
            }
        }
        Enabled = true;
        SortWindows();
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasWindows));
        ClearWindowsCommand.RaiseCanExecuteChanged();
        SetFeedback(added > 0
            ? $"Added {added} weeknight windows (Mon–Fri 21:30–07:00). Click Save Schedule to apply."
            : "Weeknight windows (Mon–Fri 21:30–07:00) are already present.", isError: false);
    }

    public void ClearWindows()
    {
        if (Windows.Count == 0) return;
        Windows.Clear();
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasWindows));
        ClearWindowsCommand.RaiseCanExecuteChanged();
        SetFeedback("Cleared all windows. Click Save Schedule to apply.", isError: false);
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
            var config = await client.GetScheduleAsync(loadCts.Token);
            if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
            dispatchToUi(() =>
            {
                if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
                ApplyConfig(config);
                HasLoaded = true;
                HasUnsavedChanges = false;
                SetFeedback("Schedule loaded from service.", isError: false);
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

    public async Task SaveAsync(CancellationToken ct = default)
    {
        var client = clientProvider();
        if (client is null)
        {
            SetFeedback("Not connected to service.", isError: true);
            return;
        }

        var tz = (TimeZoneId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(tz))
        {
            SetFeedback("Time zone ID is required.", isError: true);
            return;
        }

        foreach (var window in Windows)
        {
            if (!IsValidTime(window.StartTime) || !IsValidTime(window.EndTime) || window.StartTime == window.EndTime)
            {
                SetFeedback($"Invalid schedule window {window.DayDisplay} {window.StartTime}–{window.EndTime}.", isError: true);
                return;
            }
        }

        var payload = new SchedulePolicyConfig(
            Enabled,
            tz,
            Windows.Select(w => w.ToDto()).ToList());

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
            var saved = await client.SaveScheduleAsync(payload, effectiveCt);
            if (!IsCurrent(gen, reqVersion)) return;
            dispatchToUi(() =>
            {
                if (!IsCurrent(gen, reqVersion)) return;
                ApplyConfig(saved);
                HasLoaded = true;
                HasUnsavedChanges = false;
                SetFeedback("Weekly schedule saved successfully.", isError: false);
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

    private void ApplyConfig(SchedulePolicyConfig config)
    {
        enabled = config.Enabled;
        OnPropertyChanged(nameof(Enabled));
        timeZoneId = string.IsNullOrWhiteSpace(config.TimeZoneId) ? TimeZoneInfo.Local.Id : config.TimeZoneId;
        OnPropertyChanged(nameof(TimeZoneId));

        Windows.Clear();
        foreach (var w in config.RestrictedWindows)
            Windows.Add(new ScheduleWindowItem(w.Day, w.StartTime, w.EndTime));
        SortWindows();
        OnPropertyChanged(nameof(HasWindows));
        ClearWindowsCommand.RaiseCanExecuteChanged();
    }

    private void SortWindows()
    {
        var ordered = Windows
            .OrderBy(w => w.Day == DayOfWeek.Sunday ? 7 : (int)w.Day)
            .ThenBy(w => w.StartTime, StringComparer.Ordinal)
            .ToList();
        Windows.Clear();
        foreach (var item in ordered)
            Windows.Add(item);
    }

    private void SetFeedback(string message, bool isError)
    {
        StatusMessage = message;
        IsStatusError = isError;
    }

    public static bool IsValidTime(string value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
