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
        Action<Action> dispatchToUi)
    {
        this.clientProvider = clientProvider;
        this.cancellationTokenProvider = cancellationTokenProvider;
        this.onApiFailure = onApiFailure;
        this.dispatchToUi = dispatchToUi;

        AddWindowCommand = new RelayCommand(_ => AddWindow());
        RemoveWindowCommand = new RelayCommand(p => RemoveWindow(p as ScheduleWindowItem));
        ApplyWeeknightsPresetCommand = new RelayCommand(_ => ApplyWeeknightsPreset());
        ClearWindowsCommand = new RelayCommand(_ => ClearWindows(), _ => Windows.Count > 0);
        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(cancellationTokenProvider()), _ => !IsBusy);
        SaveCommand = new AsyncRelayCommand(_ => SaveAsync(cancellationTokenProvider()), _ => !IsBusy);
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
        private set => SetProperty(ref statusMessage, value);
    }

    public bool IsStatusError
    {
        get => isStatusError;
        private set => SetProperty(ref isStatusError, value);
    }

    public bool HasWindows => Windows.Count > 0;

    public RelayCommand AddWindowCommand { get; }
    public RelayCommand RemoveWindowCommand { get; }
    public RelayCommand ApplyWeeknightsPresetCommand { get; }
    public RelayCommand ClearWindowsCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }

    public void Reset()
    {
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

        IsBusy = true;
        try
        {
            var config = await client.GetScheduleAsync(ct);
            dispatchToUi(() =>
            {
                ApplyConfig(config);
                HasLoaded = true;
                HasUnsavedChanges = false;
                SetFeedback("Schedule loaded from service.", isError: false);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (FocusLockApiException ex)
        {
            dispatchToUi(() => SetFeedback(ex.Message, isError: true));
            onApiFailure(ex);
        }
        finally
        {
            dispatchToUi(() => IsBusy = false);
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

        IsBusy = true;
        try
        {
            var saved = await client.SaveScheduleAsync(payload, ct);
            dispatchToUi(() =>
            {
                ApplyConfig(saved);
                HasLoaded = true;
                HasUnsavedChanges = false;
                SetFeedback("Weekly schedule saved successfully.", isError: false);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (FocusLockApiException ex)
        {
            dispatchToUi(() => SetFeedback(ex.Message, isError: true));
            onApiFailure(ex);
        }
        finally
        {
            dispatchToUi(() => IsBusy = false);
        }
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
