using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Notices;
using ModsDude.Client.Core.Storage;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Modals;
using System.Windows;

namespace ModsDude.Client.Wpf.Storage;

/// <summary>
/// The content store on one volume: its settings as typed, the disks it serves, and its usage,
/// measured when the page opens and again shortly after anything changes it.
/// </summary>
/// <remarks>
/// <see cref="Store"/> is the store as saved, and null for a volume only just chosen and not saved yet.
/// Everything about usage derives from the last report of it.
/// </remarks>
public sealed partial class StoreViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan _settleDelay = TimeSpan.FromSeconds(1);

    private readonly IFilePickerService _filePicker;
    private readonly IStoreUsageService _usage;
    private readonly IBackgroundTaskReporter _backgroundTasks;
    private readonly IErrorReporter _errors;
    private readonly TimeProvider _time;
    private readonly LatestLoad _load;
    private readonly CancellationTokenSource _disposed = new();
    private readonly HashSet<StoreUsageBucket> _expanded = [];
    private CancellationTokenSource? _pending;


    public StoreViewModel(
        string volumeRoot,
        string path,
        double maxSizeGigabytes,
        IFilePickerService filePicker,
        IStoreUsageService usage,
        IBackgroundTaskReporter backgroundTasks,
        IErrorReporter errors,
        TimeProvider time,
        ILogger logger)
    {
        VolumeRoot = volumeRoot;
        _path = path;
        _maxSizeGigabytes = maxSizeGigabytes;
        _filePicker = filePicker;
        _usage = usage;
        _backgroundTasks = backgroundTasks;
        _errors = errors;
        _time = time;
        _load = new LatestLoad(x => IsMeasuring = x, logger, _disposed.Token);
    }


    public event EventHandler? Modified;

    public string VolumeRoot { get; }

    [ObservableProperty]
    private string _path;

    /// <summary>The cap, in the units somebody types. The app keeps the store within it.</summary>
    [ObservableProperty]
    private double _maxSizeGigabytes;

    /// <summary>The volumes with mod folders this store serves, as assigned on the page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServedSummary))]
    private IReadOnlyList<string> _served = [];

    /// <summary>
    /// A store with nothing to serve is listed rather than hidden. It is the one somebody is most
    /// likely to want emptied - a disk that used to hold a game and now holds only its cache.
    /// </summary>
    public string ServedSummary => Served.Count == 0
        ? "Serves no mod folders"
        : $"Serves {string.Join(", ", Served)}";

    [ObservableProperty]
    private ContentStore? _store;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMeasured))]
    [NotifyPropertyChangedFor(nameof(Rows))]
    [NotifyPropertyChangedFor(nameof(Facts))]
    [NotifyPropertyChangedFor(nameof(HasQuarantine))]
    [NotifyPropertyChangedFor(nameof(CanFreeUnused))]
    [NotifyPropertyChangedFor(nameof(FreeUnusedLabel))]
    [NotifyPropertyChangedFor(nameof(NeededWidth))]
    [NotifyPropertyChangedFor(nameof(FreeableWidth))]
    [NotifyPropertyChangedFor(nameof(RoomWidth))]
    private StoreUsageReport? _report;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isMeasuring;

    /// <summary>An action on this store is running; its other actions are disabled until it ends.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFreeUnused))]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    private bool _isBusy;

    public bool IsMeasured => Report is not null;

    public string StatusText => IsMeasuring ? "Measuring…" : string.Empty;

    public bool CanAct => IsBusy is false && Store is not null;

    public IReadOnlyList<StoreUsageRowViewModel> Rows => [.. (Report?.Rows ?? []).Select(x => new StoreUsageRowViewModel(x, _expanded))];

    public IReadOnlyList<NoticeFact> Facts => Report is StoreUsageReport report ? [.. DescribeFacts(report)] : [];

    public bool HasQuarantine => Report?.Scan.QuarantineBytes > 0;

    public bool CanFreeUnused => IsBusy is false && Report is { IsAttributed: true } report && (report.FreeableBytes > 0 || report.Scan.TemporaryBytes > 0);

    public string FreeUnusedLabel => Report is { FreeableBytes: > 0 } report
        ? $"Free {ByteSize.Describe(report.FreeableBytes)}"
        : "Free unused space";

    // The bar: what is needed, what can be freed, and the room left under the limit, as shares of
    // whichever is larger of the limit and what the store alone holds.
    public GridLength NeededWidth => Share(Report is { } report ? report.Scan.OwnBytes - report.FreeableBytes : 0);

    public GridLength FreeableWidth => Share(Report?.FreeableBytes ?? 0);

    public GridLength RoomWidth => Share(Report is { } report ? Math.Max(0, report.MaxSizeBytes - report.Scan.OwnBytes) : 1);


    [RelayCommand]
    private void PickPath()
    {
        if (_filePicker.PickFolder(string.IsNullOrWhiteSpace(Path) ? null : Path) is string folder)
        {
            // A folder that already holds other things gets the store in a folder of its own inside
            // it: the store deletes files, and must never be pointed at somebody's Documents.
            Path = ContentStore.CanBeRootAt(folder)
                ? folder
                : System.IO.Path.Combine(folder, "ModsDude store");
        }
    }

    /// <summary>Measures now, replacing any measurement still running. Does nothing for a store not saved yet.</summary>
    public Task MeasureAsync()
    {
        CancelPending();

        if (Store is not ContentStore store)
        {
            return Task.CompletedTask;
        }

        return _load.RunAsync(
            cancellationToken => MeasureWithProgressAsync(store, cancellationToken),
            report => Report = report,
            exception => _errors.ShowAsync(exception, $"measuring the store on {VolumeRoot}"));
    }

    /// <summary>
    /// Measures once things have been quiet for a moment, so a burst of changes such as an apply
    /// fetching files costs one measurement. Callable from any thread.
    /// </summary>
    public void MeasureSoon()
    {
        // Owned here: MeasureAsync reports its own failures, and a cancelled wait just ends.
        _ = Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            CancelPending();

            var pending = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
            _pending = pending;

            try
            {
                await Task.Delay(_settleDelay, _time, pending.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await MeasureAsync();
        });
    }

    public void Dispose()
    {
        CancelPending();
        _disposed.Cancel();
        _disposed.Dispose();
    }


    /// <summary>A report is about the store it measured: a store moved or resized by a save needs a new one.</summary>
    partial void OnStoreChanged(ContentStore? value)
    {
        CancelPending();
        _load.Cancel();
        Report = null;
        OnPropertyChanged(nameof(CanAct));
    }

    partial void OnPathChanged(string value)
    {
        Modified?.Invoke(this, EventArgs.Empty);
    }

    partial void OnMaxSizeGigabytesChanged(double value)
    {
        Modified?.Invoke(this, EventArgs.Empty);
    }

    private async Task<StoreUsageReport> MeasureWithProgressAsync(ContentStore store, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var task = _backgroundTasks.Begin($"Measuring the store on {VolumeRoot}", cancel: stop.Cancel);

        var progress = new Progress<ContentStoreScanProgress>(x => task.Report(
            null,
            x.FoldersScanned,
            x.TotalFolders,
            $"{x.FoldersScanned} of {x.TotalFolders} folders"));

        return await _usage.MeasureAsync(store, progress, stop.Token);
    }

    private void CancelPending()
    {
        _pending?.Cancel();
        _pending = null;
    }

    private GridLength Share(long bytes)
    {
        var whole = Report is { } report ? Math.Max(report.MaxSizeBytes, report.Scan.OwnBytes) : 1;

        return new GridLength(whole <= 0 ? 0 : Math.Max(0, bytes) / (double)whole, GridUnitType.Star);
    }

    private static IEnumerable<NoticeFact> DescribeFacts(StoreUsageReport report)
    {
        yield return new NoticeFact("Store's own", ByteSize.Describe(report.Scan.OwnBytes));
        yield return new NoticeFact("Shared with mod folders", ByteSize.Describe(report.Scan.SharedBytes));

        if (report.IsAttributed)
        {
            yield return new NoticeFact("Unused", ByteSize.Describe(report.UnusedBytes));
        }

        if (report.DuplicateBytes > 0)
        {
            yield return new NoticeFact("Duplicated in mod folders", ByteSize.Describe(report.DuplicateBytes));
        }

        yield return new NoticeFact(
            "Next sweep",
            report.Eviction.IsOverLimit
                ? $"Frees {ByteSize.Describe(report.Eviction.BytesFreed)} in {report.Eviction.Evict.Count:N0} files"
                : $"Nothing, {ByteSize.Describe(report.MaxSizeBytes - report.Scan.OwnBytes)} below the limit");

        if (report.Scan.TemporaryBytes > 0)
        {
            yield return new NoticeFact("Temporary files", ByteSize.Describe(report.Scan.TemporaryBytes));
        }

        if (report.Scan.QuarantineBytes > 0)
        {
            yield return new NoticeFact("Rescued files", $"{ByteSize.Describe(report.Scan.QuarantineBytes)} · not in any repo");
        }
    }
}
