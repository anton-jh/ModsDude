using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Persistence;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Storage;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Sidebar;
using ModsDude.Client.Wpf.Shell.Toasts;
using System.Collections.ObjectModel;
using System.IO;

namespace ModsDude.Client.Wpf.Storage;

/// <summary>
/// The content stores: which store serves each disk holding mod folders, where each store lives and
/// how large it may grow, where its space goes, and the actions that give it back.
/// </summary>
/// <remarks>
/// <para>
/// The actions on a store act on what is saved, not on what is typed, so they are disabled while
/// there are unsaved edits or a save is running.
/// </para>
/// <para>
/// Each store is measured again shortly after a blob lands in or leaves it, after a mod folder is
/// applied (which changes what is shared), and after profiles change (which changes what is needed).
/// </para>
/// </remarks>
public sealed partial class StoragePageViewModel : PageViewModel, IDisposable
{
    private const long _bytesPerGigabyte = 1024L * 1024 * 1024;

    private readonly IClientSettingsRepository _settingsRepository;
    private readonly IContentStoreMaintenance _maintenance;
    private readonly IStoreUsageService _usage;
    private readonly IContentStoreChanges _storeChanges;
    private readonly IModSyncService _sync;
    private readonly IProfileStore _profiles;
    private readonly IFilePickerService _filePicker;
    private readonly INavigationLockService _navigationLock;
    private readonly IModalService _modals;
    private readonly IToastService _toasts;
    private readonly IBackgroundTaskReporter _backgroundTasks;
    private readonly IErrorReporter _errors;
    private readonly TimeProvider _time;
    private readonly ILogger<StoragePageViewModel> _logger;

    /// <summary>
    /// Every store row ever shown, by volume, so that pointing a disk elsewhere and back does not
    /// discard a folder or size the user typed.
    /// </summary>
    private readonly Dictionary<string, StoreViewModel> _storesByVolume = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The stores as saved: what a moved row is moved from, never what is typed.</summary>
    private IReadOnlyList<ContentStore> _configured = [];

    /// <summary>The settings as last written, which every edit is compared against.</summary>
    private ClientSettings _saved;


    public StoragePageViewModel(
        IClientSettingsRepository settingsRepository,
        IGameRepository gameRepository,
        IContentStoreMaintenance maintenance,
        IStoreUsageService usage,
        IContentStoreChanges storeChanges,
        IModSyncService sync,
        IProfileStore profiles,
        IFilePickerService filePicker,
        INavigationLockService navigationLock,
        IModalService modals,
        IToastService toasts,
        IBackgroundTaskReporter backgroundTasks,
        IErrorReporter errors,
        TimeProvider time,
        ILogger<StoragePageViewModel> logger)
    {
        _settingsRepository = settingsRepository;
        _maintenance = maintenance;
        _usage = usage;
        _storeChanges = storeChanges;
        _sync = sync;
        _profiles = profiles;
        _filePicker = filePicker;
        _navigationLock = navigationLock;
        _modals = modals;
        _toasts = toasts;
        _backgroundTasks = backgroundTasks;
        _errors = errors;
        _time = time;
        _logger = logger;

        _saved = settingsRepository.Snapshot();

        // A store on a disk with no mod folders on it serves nothing, so the disks with games on
        // them are what the assignments are about.
        var modFolderVolumes = gameRepository.Games
            .SelectMany(x => x.Targets)
            .Select(x => x.ModFolder)
            .GroupBy(FileSystemHelper.NormalizeVolumeRoot)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var candidateVolumes = GetCandidateVolumes(modFolderVolumes.Select(x => x.Key), _saved);

        ModFolderVolumes = [.. modFolderVolumes.Select(x => new VolumeAssignmentViewModel(
            x.Key,
            x.Count(),
            _saved.GetServingVolume(x.Key),
            candidateVolumes))];

        foreach (var volume in ModFolderVolumes)
        {
            volume.ServingVolumeChanged += OnServingVolumeChanged;
        }

        Stores = [];
        AttachStores(maintenance.GetStores());

        _storeChanges.Changed += OnStoreChanged;
        _sync.ModFolderChanged += OnModFolderChanged;
        _profiles.Changed += OnProfilesChanged;
        _profiles.Reread += OnProfilesChanged;
    }


    public ObservableCollection<VolumeAssignmentViewModel> ModFolderVolumes { get; }

    /// <summary>One row per store: those serving a disk as assigned on the page, and every saved one.</summary>
    public ObservableCollection<StoreViewModel> Stores { get; }

    public bool HasNoVolumes => ModFolderVolumes.Count == 0;

    /// <summary>
    /// Whether what is on the page differs from what is saved. Recomputed on every edit, so changing a
    /// value back counts as no change.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveChangesCommand))]
    [NotifyCanExecuteChangedFor(nameof(FreeUnusedCommand))]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand))]
    [NotifyCanExecuteChangedFor(nameof(EmptyQuarantineCommand))]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FreeUnusedCommand))]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand))]
    [NotifyCanExecuteChangedFor(nameof(EmptyQuarantineCommand))]
    private bool _isSaving;

    public bool CanManageStores => HasUnsavedChanges is false && IsSaving is false;


    [RelayCommand(CanExecute = nameof(HasUnsavedChanges))]
    private async Task SaveChanges(CancellationToken cancellationToken)
    {
        var errors = GetValidationErrors();

        if (errors.Count > 0)
        {
            await _modals.Show(ConfirmationModalViewModel.ValidationErrors(errors));

            return;
        }

        IsSaving = true;

        try
        {
            await MoveWriteAndSweepAsync(cancellationToken);
        }
        finally
        {
            IsSaving = false;

            // A store may now be somewhere else, be allowed a different size, or exist for the first
            // time, even where only some of the moves went through.
            AttachStores(_maintenance.GetStores());
        }

        await Task.WhenAll(Stores.Select(x => x.MeasureAsync()));
    }

    [RelayCommand(CanExecute = nameof(CanManageStores))]
    private async Task FreeUnused(StoreViewModel row)
    {
        if (row.Store is not ContentStore store || row.Report is not { IsAttributed: true } report)
        {
            return;
        }

        var lines = report.Rows
            .Where(x => x.Bucket.IsUnused() && x.OwnBytes > 0)
            .Select(DescribeLoss)
            .ToList();

        if (report.Duplicates.Count > 0)
        {
            lines.Add($"Duplicated in mod folders · {Files(report.Duplicates.Count, "file")} · {ByteSize.Describe(report.DuplicateBytes)} · linked to the store");
        }

        if (report.Scan.TemporaryBytes > 0)
        {
            lines.Add($"Temporary files · {ByteSize.Describe(report.Scan.TemporaryBytes)}");
        }

        var confirmation = new ConfirmLossModalViewModel(
            $"Free {ByteSize.Describe(report.FreeableBytes + report.Scan.TemporaryBytes)} on {row.VolumeRoot}?",
            report.UnusedBytes > 0
                ? "Unused files are deleted from the store. Files in a repo download again when needed."
                : "Every mod stays installed.",
            lines,
            "Free space",
            "Cancel");

        await _modals.Show(confirmation);

        if (confirmation.Choice is not ConfirmLossChoice.Confirm)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        using var task = _backgroundTasks.Begin($"Freeing space on {row.VolumeRoot}", cancel: cancellation.Cancel);

        var progress = new Progress<StoreFreeProgress>(x => task.Report(null, x.Files, x.TotalFiles, $"{x.Files} of {x.TotalFiles} files"));

        var result = await RunAsync(
            row,
            $"freeing space in the store on {row.VolumeRoot}",
            () => _usage.FreeUnusedAsync(store, progress, cancellation.Token, Waiting(task)),
            $"Stopped freeing space on {row.VolumeRoot}");

        if (result is null)
        {
            return;
        }

        var sentences = new List<string> { $"Freed {ByteSize.Describe(result.BytesFreed)} on {row.VolumeRoot}" };

        if (result.Failed > 0)
        {
            sentences.Add($"Skipped {Files(result.Failed, "file")} that could not be changed");
        }

        sentences.AddRange(result.Linked.Refusals.Select(x => x.TrimEnd('.')));

        _toasts.Show(
            sentences.Count == 1 ? sentences[0] : string.Join(". ", sentences) + ".",
            sentences.Count == 1 ? ToastSeverity.Info : ToastSeverity.Warning);
    }

    /// <summary>Reads every file in a store and drops the ones that are no longer what their name says.</summary>
    [RelayCommand(CanExecute = nameof(CanManageStores))]
    private async Task Verify(StoreViewModel row)
    {
        if (row.Store is not ContentStore store)
        {
            return;
        }

        var reads = row.Report is { } report && report.Scan.TotalBytes > 0
            ? $"Reads {ByteSize.Describe(report.Scan.TotalBytes)} in {report.Scan.Entries.Count:N0} files."
            : "Reads every file in the store.";

        var confirmation = new ConfirmationModalViewModel(
            $"Verify the store on {row.VolumeRoot}?",
            $"{reads} Damaged files are removed and download again when needed.",
            IconKind.Question,
            "Verify",
            "Cancel");

        await _modals.Show(confirmation);

        if (confirmation.Result is false)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        using var task = _backgroundTasks.Begin($"Verifying the store on {row.VolumeRoot}", cancel: cancellation.Cancel);

        var progress = new Progress<ContentStoreVerificationProgress>(x => task.Report(
            $"{x.Checked} of {x.Total} files, {ByteSize.Describe(x.BytesRead)} of {ByteSize.Describe(x.TotalBytes)}",
            x.Checked,
            x.Total));

        var verification = await RunAsync(
            row,
            $"verifying the store on {row.VolumeRoot}",
            () => _maintenance.VerifyAsync(store, progress, cancellation.Token, Waiting(task)),
            $"Stopped verifying the store on {row.VolumeRoot}");

        if (verification is not null)
        {
            await ReportVerificationAsync(row, verification);
        }
    }

    /// <summary>Sends the files sync rescued into this store to the Recycle Bin.</summary>
    [RelayCommand(CanExecute = nameof(CanManageStores))]
    private async Task EmptyQuarantine(StoreViewModel row)
    {
        if (row.Store is not ContentStore store)
        {
            return;
        }

        var confirmation = new ConfirmationModalViewModel(
            "Move the rescued files to the Recycle Bin?",
            $"The files in {store.QuarantinePath} are not in any repo. They are gone once the Recycle Bin is emptied.",
            IconKind.Warning,
            "Move to Recycle Bin",
            "Cancel");

        await _modals.Show(confirmation);

        if (confirmation.Result is false)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        using var task = _backgroundTasks.Begin($"Moving rescued files on {row.VolumeRoot} to the Recycle Bin", cancel: cancellation.Cancel);

        var recycled = await RunAsync(
            row,
            $"moving rescued files on {row.VolumeRoot} to the Recycle Bin",
            async () => new Recycled(await _maintenance.RecycleQuarantineAsync(store, cancellation.Token, Waiting(task))),
            $"Stopped moving rescued files on {row.VolumeRoot}");

        row.MeasureSoon();

        if (recycled is null)
        {
            return;
        }

        if (recycled.Bytes is long bytes)
        {
            _toasts.Show($"Moved {ByteSize.Describe(bytes)} of rescued files to the Recycle Bin");
        }
        else
        {
            await _modals.Show(ConfirmationModalViewModel.Notice(
                "Could not move to the Recycle Bin",
                $"The rescued files are still in {store.QuarantinePath}."));
        }
    }

    public void Dispose()
    {
        _storeChanges.Changed -= OnStoreChanged;
        _sync.ModFolderChanged -= OnModFolderChanged;
        _profiles.Changed -= OnProfilesChanged;
        _profiles.Reread -= OnProfilesChanged;

        foreach (var volume in ModFolderVolumes)
        {
            volume.ServingVolumeChanged -= OnServingVolumeChanged;
        }

        foreach (var store in _storesByVolume.Values)
        {
            store.Modified -= OnSettingEdited;
            store.Dispose();
        }

        _navigationLock.ReleaseLock(this);
    }


    protected override void Init()
    {
        // Each reports its own failure.
        foreach (var store in Stores)
        {
            _ = store.MeasureAsync();
        }
    }


    /// <summary>Gives each row the saved store on its volume, and lists any saved store that has no row yet.</summary>
    private void AttachStores(IReadOnlyList<ContentStore> stores)
    {
        _configured = stores;

        RefreshStores();

        foreach (var row in _storesByVolume.Values)
        {
            row.Store = stores.FirstOrDefault(x => string.Equals(x.VolumeRoot, row.VolumeRoot, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// One row per volume that serves a disk as assigned on the page, or that has a saved store, rebuilt
    /// whenever an assignment changes.
    /// </summary>
    /// <remarks>
    /// Stores that serve nothing are listed too: a disk that held a game keeps its cache until it is
    /// freed or swept.
    /// </remarks>
    private void RefreshStores()
    {
        var volumes = ModFolderVolumes
            .Select(x => x.ServingVolume)
            .Concat(_saved.Stores.Keys)
            .Concat(_configured.Select(x => x.VolumeRoot))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Stores.Clear();

        foreach (var volume in volumes)
        {
            if (_storesByVolume.TryGetValue(volume, out var row) is false)
            {
                var saved = _saved.Stores.GetValueOrDefault(volume);

                row = new StoreViewModel(
                    volume,
                    saved?.Path ?? ContentStoreSettings.GetDefaultPath(volume),
                    (saved?.MaxSizeBytes ?? ContentStoreSettings.DefaultMaxSizeBytes) / (double)_bytesPerGigabyte,
                    _filePicker,
                    _usage,
                    _backgroundTasks,
                    _errors,
                    _time,
                    _logger);

                row.Modified += OnSettingEdited;
                _storesByVolume[volume] = row;
            }

            row.Served = [.. ModFolderVolumes
                .Where(x => string.Equals(x.ServingVolume, volume, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.VolumeRoot)];

            Stores.Add(row);
        }
    }

    /// <summary>
    /// Moves every saved store whose folder was changed, one at a time, writing each new folder down as
    /// its move completes.
    /// </summary>
    /// <returns>False where a move was refused, failed or stopped; the rest of the page is then left unsaved.</returns>
    private async Task<bool> MoveStoresAsync(CancellationToken cancellationToken)
    {
        // A row with no saved store has nothing to move: its folder is written with the rest.
        foreach (var row in Stores.Where(StorePathDiffersFromSaved).ToList())
        {
            if (row.Store is not ContentStore store)
            {
                continue;
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var task = _backgroundTasks.Begin($"Moving the store on {row.VolumeRoot}", cancel: cancellation.Cancel);

            var progress = new Progress<ContentStoreMoveProgress>(x => task.Report(
                null,
                x.BytesCopied,
                x.TotalBytes,
                $"{ByteSize.Describe(x.BytesCopied)} / {ByteSize.Describe(x.TotalBytes)}"));

            var destination = row.Path;

            try
            {
                await Task.Run(() => _maintenance.MoveAsync(
                    store,
                    destination,
                    () => WriteStorePath(row.VolumeRoot, destination),
                    progress,
                    cancellation.Token,
                    Waiting(task)));
            }
            catch (OperationCanceledException)
            {
                _toasts.Show($"Stopped moving the store on {row.VolumeRoot}. It is still in {store.RootPath}.", ToastSeverity.Warning);

                return false;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Moving the store on {VolumeRoot} to {Destination} failed.", row.VolumeRoot, destination);

                await _modals.Show(ConfirmationModalViewModel.Refusal(
                    "Could not move the store",
                    exception is UserFriendlyException friendly ? friendly.Describe() : "Try again."));

                return false;
            }
            finally
            {
                _saved = _settingsRepository.Snapshot();
                OnSettingEdited();
            }
        }

        return true;
    }

    private async Task MoveWriteAndSweepAsync(CancellationToken cancellationToken)
    {
        if (await MoveStoresAsync(cancellationToken) is false)
        {
            return;
        }

        WriteSettings();

        _toasts.Show("Saved storage settings");

        // A limit that has just come down is the third way a store ends up over it, and the only one
        // with a person watching. Before the measure, so what the rows then report is the size after
        // the trim rather than a number that shrinks a second later on its own.
        await _maintenance.SweepAllAsync(cancellationToken);
    }

    /// <summary>Writes a moved store's folder down, keeping its saved size: the rest of the page is saved after every move is done.</summary>
    private void WriteStorePath(string volumeRoot, string path)
    {
        _settingsRepository.Update(settings => settings.Stores[volumeRoot] = new ContentStoreSettings()
        {
            Path = path,
            MaxSizeBytes = settings.Stores.GetValueOrDefault(volumeRoot)?.MaxSizeBytes ?? ContentStoreSettings.DefaultMaxSizeBytes
        });
    }

    private void WriteSettings()
    {
        _settingsRepository.Update(settings =>
        {
            foreach (var volume in ModFolderVolumes)
            {
                settings.StoreAssignments[volume.VolumeRoot] = volume.ServingVolume;
            }

            // Entries for volumes that no longer serve anything are left alone: they cost nothing, and
            // dropping them would throw away a size the user set on a disk they are between uses of.
            foreach (var store in Stores)
            {
                settings.Stores[store.VolumeRoot] = new ContentStoreSettings()
                {
                    Path = store.Path,
                    MaxSizeBytes = ToBytes(store.MaxSizeGigabytes)
                };
            }
        });

        _saved = _settingsRepository.Snapshot();
        OnSettingEdited();
    }

    /// <summary>
    /// Runs one action on a store with its buttons disabled. A failure shows the error modal; a cancel
    /// shows a toast. The work carries on if the page is left, tracked in the progress strip.
    /// </summary>
    /// <returns>What the work answered, or null where it failed or was cancelled.</returns>
    private async Task<T?> RunAsync<T>(StoreViewModel row, string context, Func<Task<T>> work, string stoppedMessage)
        where T : class
    {
        row.IsBusy = true;

        try
        {
            return await Task.Run(work);
        }
        catch (OperationCanceledException)
        {
            _toasts.Show(stoppedMessage, ToastSeverity.Warning);

            return null;
        }
        catch (Exception exception)
        {
            await _errors.ShowAsync(exception, context);

            return null;
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    /// <summary>
    /// What a finished pass found: a toast when nothing is left to do, a modal naming the mod folders
    /// to re-apply when there is. Dropping a bad blob does not repair a mod folder linked to it.
    /// </summary>
    private async Task ReportVerificationAsync(StoreViewModel row, StoreVerificationReport report)
    {
        var result = report.Result;
        var kept = result.Corrupt.Count - result.Removed;

        if (report.Affected.Count == 0)
        {
            var sentences = new List<string>
            {
                result.FoundProblems
                    ? $"Removed {Files(result.Removed, "damaged file")} from the store on {row.VolumeRoot}"
                    : $"Verified {Files(result.Checked, "file")} on {row.VolumeRoot}"
            };

            if (kept > 0)
            {
                sentences.Add(kept == 1 ? "1 damaged file is in use and was not removed" : $"{kept} damaged files are in use and were not removed");
            }

            if (result.Unreadable > 0)
            {
                sentences.Add($"Could not read {Files(result.Unreadable, "file")}");
            }

            _toasts.Show(
                sentences.Count == 1 ? sentences[0] : string.Join(". ", sentences) + ".",
                result.FoundProblems || result.Unreadable > 0 ? ToastSeverity.Warning : ToastSeverity.Info);

            return;
        }

        await _modals.Show(ConfirmationModalViewModel.Notice(
            "Damaged files found",
            $"{result.Corrupt.Count} of {result.Checked} files are damaged. Removed {result.Removed}."
                + (kept > 0 ? $" {kept} are in use and were not removed." : string.Empty)
                + "\n\nRe-apply these mod folders:\n"
                + string.Join('\n', report.Affected.Select(x =>
                    $"  • {x.ModFolder}{(x.ProfileName is string name ? $" · {name}" : "")} · {x.Mods} mod{(x.Mods == 1 ? "" : "s")}"))));
    }

    private static string DescribeLoss(StoreUsageRow source)
    {
        var line = $"{StoreUsageRowViewModel.LabelOf(source.Bucket)} · {Files(source.Items.Count(x => x.IsShared is false), "file")} · {ByteSize.Describe(source.OwnBytes)}";

        return source.Bucket is StoreUsageBucket.NotInRepos
            ? $"{line} · can't be downloaded again"
            : line;
    }

    /// <summary>Shown only while the store is held by something else, such as an apply.</summary>
    private static Action Waiting(IBackgroundTask task) => () => task.Report("Waiting for an apply to finish");

    private void OnServingVolumeChanged(object? sender, EventArgs e)
    {
        RefreshStores();
        OnSettingEdited();
    }

    private void OnSettingEdited(object? sender, EventArgs e)
    {
        OnSettingEdited();
    }

    private void OnSettingEdited()
    {
        HasUnsavedChanges = DiffersFromSaved();
    }

    partial void OnHasUnsavedChangesChanged(bool value)
    {
        _navigationLock.SetLock(this, value);
    }

    private bool DiffersFromSaved()
    {
        return ModFolderVolumes.Any(x => string.Equals(x.ServingVolume, _saved.GetServingVolume(x.VolumeRoot), StringComparison.OrdinalIgnoreCase) is false)
            || Stores.Any(StoreDiffersFromSaved);
    }

    /// <summary>Compared against what a store with no saved entry is given, which is what the row starts from.</summary>
    private bool StoreDiffersFromSaved(StoreViewModel store)
    {
        var saved = _saved.Stores.GetValueOrDefault(store.VolumeRoot);

        return StorePathDiffersFromSaved(store)
            || ToBytes(store.MaxSizeGigabytes) != (saved?.MaxSizeBytes ?? ContentStoreSettings.DefaultMaxSizeBytes);
    }

    /// <inheritdoc cref="StoreDiffersFromSaved"/>
    private bool StorePathDiffersFromSaved(StoreViewModel store)
        => store.Path != (_saved.Stores.GetValueOrDefault(store.VolumeRoot)?.Path ?? ContentStoreSettings.GetDefaultPath(store.VolumeRoot));

    private List<string> GetValidationErrors()
    {
        var errors = new List<string>();

        foreach (var store in Stores)
        {
            if (string.IsNullOrWhiteSpace(store.Path))
            {
                errors.Add($"The store on {store.VolumeRoot} needs a folder.");
            }
            if (store.MaxSizeGigabytes <= 0)
            {
                errors.Add($"The store on {store.VolumeRoot} needs a maximum size.");
            }
        }

        return errors;
    }

    private void OnStoreChanged(string storeRoot)
    {
        foreach (var store in Stores.Where(x => x.Store is ContentStore saved && FileSystemHelper.ArePathsEqual(saved.RootPath, storeRoot)))
        {
            store.MeasureSoon();
        }
    }

    private void OnModFolderChanged(string modFolder) => MeasureAllSoon();

    private void OnProfilesChanged(Guid repoId) => MeasureAllSoon();

    private void MeasureAllSoon()
    {
        foreach (var store in Stores)
        {
            store.MeasureSoon();
        }
    }

    private static long ToBytes(double gigabytes) => (long)(gigabytes * _bytesPerGigabyte);

    private static string Files(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

    private static IReadOnlyList<string> GetCandidateVolumes(IEnumerable<string> modFolderVolumes, ClientSettings settings)
    {
        var drives = DriveInfo.GetDrives()
            .Where(x => x.DriveType == DriveType.Fixed && x.IsReady)
            .Select(x => FileSystemHelper.NormalizeVolumeRoot(x.RootDirectory.FullName));

        return drives
            .Concat(modFolderVolumes)
            .Concat(settings.Stores.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed record Recycled(long? Bytes);
}
