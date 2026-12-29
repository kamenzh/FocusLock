using System.Collections.ObjectModel;
using System.Globalization;
using FocusLock.Client;
using Shared;

namespace LockController.ViewModels;

public sealed class AuditRowItem
{
    public DateTimeOffset TimestampUtc { get; init; }
    public string LocalTimestamp => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string Event { get; init; } = "";
    public string Category { get; init; } = "Commands";
    public string BadgeKind { get; init; } = "Info";
    public string ReasonCode { get; init; } = "—";
    public string SequenceDisplay { get; init; } = "—";
    public string ShortHash { get; init; } = "—";
    public string FullHash { get; init; } = "";
}

public sealed class AuditViewModel : ObservableObject
{
    public const string FilterAll = "All";
    public const string FilterCommands = "Commands";
    public const string FilterAccount = "Account";
    public const string FilterAuthFailures = "Auth Failures";

    private readonly Func<IFocusLockClient?> clientProvider;
    private readonly Func<CancellationToken> cancellationTokenProvider;
    private readonly Action<FocusLockApiException> onApiFailure;
    private readonly Action<Action> dispatchToUi;
    private readonly Func<int> requestVersionProvider;
    private readonly object loadGate = new();

    private readonly List<AuditRowItem> allEntries = [];

    private CancellationTokenSource? activeLoadCts;
    private int activeOperations;
    private int generation;
    private int loadSequence;

    private bool hasLoaded;
    private bool chainValid;
    private int verifiedEntries;
    private int? brokenAtIndex;
    private string chainBannerTitle = "Audit log has not been loaded yet.";
    private string chainBannerState = "Neutral";
    private string selectedFilter = FilterAll;
    private int totalEntryCount;
    private bool isBusy;
    private string? statusMessage;
    private bool isStatusError;

    public AuditViewModel(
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

        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(cancellationTokenProvider()), _ => !IsBusy, HandleUnexpectedError);
    }

    public IReadOnlyList<string> FilterOptions { get; } =
    [
        FilterAll,
        FilterCommands,
        FilterAccount,
        FilterAuthFailures
    ];

    public ObservableCollection<AuditRowItem> FilteredEntries { get; } = [];

    public bool HasLoaded
    {
        get => hasLoaded;
        private set => SetProperty(ref hasLoaded, value);
    }

    public bool ChainValid
    {
        get => chainValid;
        private set => SetProperty(ref chainValid, value);
    }

    public int VerifiedEntries
    {
        get => verifiedEntries;
        private set => SetProperty(ref verifiedEntries, value);
    }

    public int? BrokenAtIndex
    {
        get => brokenAtIndex;
        private set => SetProperty(ref brokenAtIndex, value);
    }

    public string ChainBannerTitle
    {
        get => chainBannerTitle;
        private set => SetProperty(ref chainBannerTitle, value);
    }

    public string ChainBannerState
    {
        get => chainBannerState;
        private set => SetProperty(ref chainBannerState, value);
    }

    public string SelectedFilter
    {
        get => selectedFilter;
        set
        {
            if (SetProperty(ref selectedFilter, value))
                ApplyFilter();
        }
    }

    public int TotalEntryCount
    {
        get => totalEntryCount;
        private set => SetProperty(ref totalEntryCount, value);
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
                RefreshCommand.RaiseCanExecuteChanged();
        }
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

    public void Reset()
    {
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref loadSequence);
        CancelActiveLoad();

        dispatchToUi(() =>
        {
            allEntries.Clear();
            FilteredEntries.Clear();
            HasLoaded = false;
            ChainValid = false;
            VerifiedEntries = 0;
            BrokenAtIndex = null;
            TotalEntryCount = 0;
            ChainBannerTitle = "Audit log has not been loaded yet.";
            ChainBannerState = "Neutral";
            StatusMessage = null;
            IsStatusError = false;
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
            var response = await client.GetAuditAsync(loadCts.Token);
            if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
            dispatchToUi(() =>
            {
                if (!IsCurrentLoad(gen, reqVersion, seq, loadCts)) return;
                ApplyResponse(response);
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
                    StatusMessage = ex.Message;
                    IsStatusError = true;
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
        dispatchToUi(() =>
        {
            StatusMessage = $"Unexpected error: {ex.Message}";
            IsStatusError = true;
        });
    }

    private void ApplyResponse(AuditLogResponse response)
    {
        HasLoaded = true;
        ChainValid = response.ChainValid;
        VerifiedEntries = response.VerifiedEntries;
        BrokenAtIndex = response.BrokenAtIndex;

        if (response.ChainValid)
        {
            ChainBannerState = "Verified";
            ChainBannerTitle = $"✓ Cryptographic hash chain verified ({response.VerifiedEntries} entries)";
        }
        else
        {
            ChainBannerState = "Broken";
            var indexLabel = response.BrokenAtIndex.HasValue ? $"entry #{response.BrokenAtIndex.Value}" : "unknown entry";
            ChainBannerTitle = $"⚠ Audit chain integrity failure at {indexLabel}";
        }

        allEntries.Clear();
        foreach (var entry in response.Entries.OrderByDescending(e => e.TimestampUtc).ThenByDescending(e => e.Sequence ?? 0))
        {
            var category = ClassifyCategory(entry.Event);
            var badge = ClassifyBadge(entry.Event, category);
            var shortHash = string.IsNullOrWhiteSpace(entry.EntryHash)
                ? "—"
                : entry.EntryHash.Length > 12 ? entry.EntryHash[..12] + "…" : entry.EntryHash;

            allEntries.Add(new AuditRowItem
            {
                TimestampUtc = entry.TimestampUtc,
                Event = entry.Event,
                Category = category,
                BadgeKind = badge,
                ReasonCode = string.IsNullOrWhiteSpace(entry.ReasonCode) ? "—" : entry.ReasonCode,
                SequenceDisplay = entry.Sequence.HasValue ? $"#{entry.Sequence.Value}" : "—",
                ShortHash = shortHash,
                FullHash = entry.EntryHash ?? ""
            });
        }

        TotalEntryCount = allEntries.Count;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        FilteredEntries.Clear();
        foreach (var item in allEntries)
        {
            if (SelectedFilter == FilterAll || string.Equals(item.Category, SelectedFilter, StringComparison.Ordinal))
                FilteredEntries.Add(item);
        }
    }

    public static string ClassifyCategory(string eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName)) return FilterCommands;
        if (eventName.Contains("Auth", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Replay", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Rejected", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Denied", StringComparison.OrdinalIgnoreCase))
        {
            return FilterAuthFailures;
        }
        if (eventName.Contains("Account", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Session", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("SignOut", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Recovery", StringComparison.OrdinalIgnoreCase))
        {
            return FilterAccount;
        }
        return FilterCommands;
    }

    public static string ClassifyBadge(string eventName, string category)
    {
        if (category == FilterAuthFailures) return "Danger";
        if (eventName.Contains("Unlock", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Enabled", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Bonus", StringComparison.OrdinalIgnoreCase))
            return "Success";
        if (eventName.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Lock", StringComparison.OrdinalIgnoreCase))
            return "Warning";
        return "Info";
    }
}
