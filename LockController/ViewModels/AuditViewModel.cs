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

    private readonly List<AuditRowItem> allEntries = [];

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
        Action<Action> dispatchToUi)
    {
        this.clientProvider = clientProvider;
        this.cancellationTokenProvider = cancellationTokenProvider;
        this.onApiFailure = onApiFailure;
        this.dispatchToUi = dispatchToUi;

        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(cancellationTokenProvider()), _ => !IsBusy);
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
        private set => SetProperty(ref statusMessage, value);
    }

    public bool IsStatusError
    {
        get => isStatusError;
        private set => SetProperty(ref isStatusError, value);
    }

    public AsyncRelayCommand RefreshCommand { get; }

    public void Reset()
    {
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

        IsBusy = true;
        try
        {
            var response = await client.GetAuditAsync(ct);
            dispatchToUi(() =>
            {
                ApplyResponse(response);
                StatusMessage = null;
                IsStatusError = false;
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (FocusLockApiException ex)
        {
            dispatchToUi(() =>
            {
                StatusMessage = ex.Message;
                IsStatusError = true;
            });
            onApiFailure(ex);
        }
        finally
        {
            dispatchToUi(() => IsBusy = false);
        }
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

    private static string ClassifyBadge(string eventName, string category)
    {
        if (category == FilterAuthFailures) return "Danger";
        if (eventName.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Lock", StringComparison.OrdinalIgnoreCase))
            return "Warning";
        if (eventName.Contains("Enabled", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Unlock", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Bonus", StringComparison.OrdinalIgnoreCase))
            return "Success";
        return "Info";
    }
}
