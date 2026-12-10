using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core;
using ModsDude.Client.Core.Builds;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Imagery;
using ModsDude.Client.Core.Persistence;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Startup;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Transfers;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Toasts;
using ModsDude.Client.Wpf.Shell.Updates;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;

namespace ModsDude.Client.Wpf.Settings;

/// <summary>
/// Machine-wide settings: which store serves each disk holding mod folders, where those stores live
/// and how large they may grow, the image cache, transfers, notifications and updates. Where the
/// space in the stores goes, and freeing it, is on the storage page this links to.
/// </summary>
/// <remarks>
/// Emptying the image cache acts on what is saved, not on what is typed, so it is disabled while there
/// are unsaved edits.
/// </remarks>
public partial class SettingsPageViewModel
    : PageViewModel, IDisposable
{
    private const long _bytesPerGigabyte = 1024L * 1024 * 1024;

    private readonly IClientSettingsRepository _settingsRepository;
    private readonly IContentStoreMaintenance _maintenance;
    private readonly IShellNavigationService _navigation;
    private readonly IModImageCache _imageCache;
    private readonly INavigationLockService _navigationLockService;
    private readonly IModalService _modalService;
    private readonly IToastService _toasts;
    private readonly IFilePickerService _filePickerService;
    private readonly IBackgroundTaskReporter _backgroundTasks;
    private readonly TransferLimits _transferLimits;
    private readonly IAutostartService _autostart;
    private readonly IAppUpdater _updater;
    private readonly IAppLifetime _lifetime;
    private readonly ILogger<SettingsPageViewModel> _logger;
    private readonly Dictionary<string, ContentStoreViewModel> _storesByVolume = [];

    /// <summary>The stores as saved, keyed by volume: what a moved row is moved from, never what is typed.</summary>
    private IReadOnlyDictionary<string, ContentStore> _configuredStores =
        new Dictionary<string, ContentStore>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The settings as last written, which every edit is compared against.</summary>
    private ClientSettings _saved;


    public SettingsPageViewModel(
        IClientSettingsRepository settingsRepository,
        IGameRepository gameRepository,
        IContentStoreMaintenance maintenance,
        IShellNavigationService navigation,
        IModImageCache imageCache,
        IFilePickerService filePickerService,
        IModalService modalService,
        IToastService toasts,
        INavigationLockService navigationLockService,
        IBackgroundTaskReporter backgroundTasks,
        TransferLimits transferLimits,
        IAutostartService autostart,
        IAppUpdater updater,
        IAppLifetime lifetime,
        ILogger<SettingsPageViewModel> logger)
    {
        _lifetime = lifetime;
        _logger = logger;
        _settingsRepository = settingsRepository;
        _maintenance = maintenance;
        _navigation = navigation;
        _imageCache = imageCache;
        _filePickerService = filePickerService;
        _modalService = modalService;
        _toasts = toasts;
        _navigationLockService = navigationLockService;
        _backgroundTasks = backgroundTasks;
        _transferLimits = transferLimits;
        _autostart = autostart;
        _updater = updater;
        _updater.Changed += OnUpdaterChanged;

        var settings = settingsRepository.Snapshot();
        _saved = settings;

        // A store on a disk with no mod folders on it serves nothing, so the disks with games on
        // them are what the page is about.
        var modFolderVolumes = gameRepository.Games
            .SelectMany(x => x.Targets)
            .Select(x => x.ModFolder)
            .GroupBy(FileSystemHelper.NormalizeVolumeRoot)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var candidateVolumes = GetCandidateVolumes(modFolderVolumes.Select(x => x.Key), settings);

        ModFolderVolumes = [];
        Stores = [];

        ImageCache = new ImageCacheViewModel(
            settings.ImageCache.Path,
            settings.ImageCache.MaxSizeBytes / (double)_bytesPerGigabyte,
            filePickerService);
        ImageCache.Modified += OnSettingEdited;

        // Straight into the fields, so loading the page does not count as an edit.
        _downloadLimit = DescribeLimit(settings.Transfers.DownloadBytesPerSecond);
        _uploadLimit = DescribeLimit(settings.Transfers.UploadBytesPerSecond);
        _backgroundDownloadLimit = DescribeLimit(settings.Transfers.BackgroundDownloadBytesPerSecond);
        _downloadAhead = settings.DownloadAhead.Enabled;
        _closeToTray = settings.Background.CloseToTray;
        _notifyDrift = settings.Notifications.Drift;
        _notifyDriftOnGameStart = settings.Notifications.DriftOnGameStart;
        _notifyCheckInReminders = settings.Notifications.CheckInReminders;
        _notifyFinishedActions = settings.Notifications.FinishedActions;
        _notifyFriendActivity = settings.Notifications.FriendActivity;
        _startWithWindows = autostart.State is AutostartState.On;

        foreach (var volume in modFolderVolumes)
        {
            var row = new VolumeAssignmentViewModel(
                volume.Key,
                volume.Count(),
                settings.GetServingVolume(volume.Key),
                candidateVolumes);

            row.ServingVolumeChanged += OnServingVolumeChanged;
            ModFolderVolumes.Add(row);
        }

        RefreshStores();
    }


    public ObservableCollection<VolumeAssignmentViewModel> ModFolderVolumes { get; }
    public ObservableCollection<ContentStoreViewModel> Stores { get; }
    public ImageCacheViewModel ImageCache { get; }

    public bool HasVolumes => ModFolderVolumes.Count > 0;
    public bool HasNoVolumes => ModFolderVolumes.Count == 0;
    public bool HasStores => Stores.Count > 0;

    /// <summary>
    /// Whether what is on the page differs from what is saved. Recomputed on every edit, so changing a
    /// value back counts as no change.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveChangesCommand))]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    [NotifyCanExecuteChangedFor(nameof(EmptyImageCacheCommand))]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    [NotifyCanExecuteChangedFor(nameof(EmptyImageCacheCommand))]
    private bool _isBusy;

    /// <summary>
    /// The download limit in Mbit/s, as typed. Text rather than a number, because empty is the
    /// ordinary value - no limit - and a numeric box has nowhere to put that.
    /// </summary>
    [ObservableProperty]
    private string _downloadLimit;

    /// <inheritdoc cref="DownloadLimit"/>
    [ObservableProperty]
    private string _uploadLimit;

    /// <summary>The limit on downloading ahead, on top of <see cref="DownloadLimit"/>. See <see cref="DownloadLimit"/>.</summary>
    [ObservableProperty]
    private string _backgroundDownloadLimit;

    /// <summary>Whether mods are downloaded ahead. See <see cref="DownloadAheadSettings"/>.</summary>
    [ObservableProperty]
    private bool _downloadAhead;

    /// <summary>Whether closing the window hides it to the tray. See <see cref="BackgroundSettings"/>.</summary>
    [ObservableProperty]
    private bool _closeToTray;

    // Which Windows notifications may be sent while the window is not in front. See NotificationSettings.

    [ObservableProperty]
    private bool _notifyDrift;

    [ObservableProperty]
    private bool _notifyDriftOnGameStart;

    [ObservableProperty]
    private bool _notifyCheckInReminders;

    [ObservableProperty]
    private bool _notifyFinishedActions;

    [ObservableProperty]
    private bool _notifyFriendActivity;

    /// <summary>
    /// Whether the app starts with Windows. Read from Windows rather than from a setting of ours - see
    /// <see cref="AutostartService"/> - so this is what the registry said when the page was opened.
    /// </summary>
    [ObservableProperty]
    private bool _startWithWindows;

    /// <summary>The build this copy is, for the line above the update status.</summary>
    public string BuildText => $"Build {AppBuild.Description}";

    /// <summary>What the updater is doing, in a sentence.</summary>
    public string UpdateStatusText => _updater.StatusText;

    /// <summary>Whether there is a downloaded version to restart into.</summary>
    public bool IsUpdateReady => _updater.ReadyBuild is not null;

    /// <summary>Looks for an update now instead of at the next round. Only an installed copy has one to look for.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdates() => _updater.CheckAsync();

    private bool CanCheckForUpdates() => _updater.CanCheck;

    /// <summary>
    /// Leaving goes through the app lifetime, which asks once about running work and unsaved settings alike.
    /// </summary>
    [RelayCommand]
    private Task RestartToUpdate() => _updater.RestartAsync();

    [RelayCommand]
    private Task Restart() => _lifetime.RestartAsync();

    [RelayCommand]
    private Task Quit() => _lifetime.QuitAsync();

    /// <summary>
    /// The updater reports from whichever thread it happened to be on; everything bound here is the UI's.
    /// </summary>
    private void OnUpdaterChanged(object? sender, EventArgs e)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            OnPropertyChanged(nameof(UpdateStatusText));
            OnPropertyChanged(nameof(IsUpdateReady));
            CheckForUpdatesCommand.NotifyCanExecuteChanged();
        });
    }

    /// <summary>False for an install that may not register itself, which is the whole of a debug build.</summary>
    public bool IsAutostartAvailable => _autostart.IsAvailable;

    /// <summary>
    /// The line under the box: what it does, or why it cannot be ticked, or that Windows has it switched
    /// off - the one state where ticking and saving would otherwise look like it had worked and not.
    /// </summary>
    public string AutostartNote => _autostart.State switch
    {
        AutostartState.NotAvailable => IsAutostartAvailable is false && AppIdentity.IsProduction is false
            ? $"Not available in {AppIdentity.DisplayName}"
            : "Only available when ModsDude is installed",
        AutostartState.DisabledInWindows =>
            "Turned off in the Windows startup settings. Tick this and save to turn it back on.",
        _ => "Starts hidden in the tray"
    };

    public bool CanManage => HasUnsavedChanges is false && IsBusy is false;

    [RelayCommand]
    private void OpenStorage() => _navigation.GoToStorage();


    [RelayCommand(CanExecute = nameof(HasUnsavedChanges))]
    public async Task SaveChanges(CancellationToken cancellationToken)
    {
        var errors = GetValidationErrors();

        if (errors.Count > 0)
        {
            var modal = ConfirmationModalViewModel.ValidationErrors(errors);
            await _modalService.Show(modal);

            return;
        }

        await ApplyAutostartAsync();

        if (await MoveStoresAsync(cancellationToken) is false)
        {
            return;
        }

        var previousImageCache = _saved.ImageCache.Path;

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

            settings.ImageCache.Path = ImageCache.Path;
            settings.ImageCache.MaxSizeBytes = ToBytes(ImageCache.MaxSizeGigabytes);

            settings.Transfers.DownloadBytesPerSecond = ParseLimit(DownloadLimit);
            settings.Transfers.UploadBytesPerSecond = ParseLimit(UploadLimit);
            settings.Transfers.BackgroundDownloadBytesPerSecond = ParseLimit(BackgroundDownloadLimit);
            settings.DownloadAhead.Enabled = DownloadAhead;

            settings.Background.CloseToTray = CloseToTray;
            settings.Notifications.Drift = NotifyDrift;
            settings.Notifications.DriftOnGameStart = NotifyDriftOnGameStart;
            settings.Notifications.CheckInReminders = NotifyCheckInReminders;
            settings.Notifications.FinishedActions = NotifyFinishedActions;
            settings.Notifications.FriendActivity = NotifyFriendActivity;
        });

        // Into the live limiters as well as the file, so a download already running slows down - or
        // speeds up - from its next read rather than from the next start of the app.
        _transferLimits.Apply(_settingsRepository.Read(x => x.Transfers));

        _saved = _settingsRepository.Snapshot();
        OnSettingEdited();

        if (FileSystemHelper.ArePathsEqual(previousImageCache, _saved.ImageCache.Path) is false)
        {
            await Task.Run(() => _imageCache.Clear(previousImageCache), cancellationToken);
        }

        _toasts.Show("Saved settings");

        // A limit that has just come down is the third way a store ends up over it, and the only one
        // with a person watching. Before the measure, so what the rows then report is the size after
        // the trim rather than a number that shrinks a second later on its own.
        await _maintenance.SweepAllAsync(cancellationToken);

        // The stores may now be somewhere else or allowed to be a different size, so what was
        // measured a moment ago is about a different set of folders.
        await RefreshUsageAsync();
    }

    /// <summary>
    /// Empties the machine's image cache. Costs re-fetching thumbnails and nothing else, so it is
    /// the one of these that does not ask first.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanManage))]
    public async Task EmptyImageCache()
    {
        if (await RunAsync(_imageCache.Clear) is not { } reclaimed)
        {
            return;
        }

        _toasts.Show($"Emptied the image cache and freed {ByteSize.Describe(reclaimed.Value)}");

        await RefreshUsageAsync();
    }

    public void Dispose()
    {
        _updater.Changed -= OnUpdaterChanged;

        foreach (var volume in ModFolderVolumes)
        {
            volume.ServingVolumeChanged -= OnServingVolumeChanged;
        }

        ImageCache.Modified -= OnSettingEdited;

        foreach (var store in _storesByVolume.Values)
        {
            store.Modified -= OnSettingEdited;
        }

        _navigationLockService.ReleaseLock(this);
    }


    protected override Task InitAsync()
    {
        return RefreshUsageAsync();
    }


    /// <summary>
    /// Counts what every store and the image cache are holding, off the UI thread. WPF marshals the
    /// property changes back to the dispatcher itself.
    /// </summary>
    private async Task RefreshUsageAsync()
    {
        var rows = Stores.ToList();
        var imageCache = ImageCache;

        await Task.Run(() =>
        {
            var stores = _maintenance.GetStores();

            _configuredStores = stores.ToDictionary(x => x.VolumeRoot, StringComparer.OrdinalIgnoreCase);

            foreach (var row in rows)
            {
                // A row with no store behind it is one whose volume was only just chosen and never
                // saved. Reporting it as empty is true: there is no folder yet.
                row.Usage = _configuredStores.TryGetValue(row.VolumeRoot, out var store)
                    ? store.Scan(null, CancellationToken.None)
                    : ContentStoreScan.Empty;
            }

            imageCache.Usage = _imageCache.Measure();
        });
    }

    /// <summary>
    /// Moves every store whose folder was changed, one at a time, writing each new folder down as its
    /// move completes.
    /// </summary>
    /// <returns>False where a move was refused, failed or stopped; the rest of the page is then left unsaved.</returns>
    private async Task<bool> MoveStoresAsync(CancellationToken cancellationToken)
    {
        foreach (var row in Stores.Where(StorePathDiffersFromSaved).ToList())
        {
            if (FindStore(row) is not ContentStore store)
            {
                continue;
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var task = Announce($"Moving the store on {row.VolumeRoot}", cancellation.Cancel);

            var progress = new Progress<ContentStoreMoveProgress>(x => task.Report(
                null,
                x.BytesCopied,
                x.TotalBytes,
                $"{ByteSize.Describe(x.BytesCopied)} / {ByteSize.Describe(x.TotalBytes)}"));

            var destination = row.Path;

            try
            {
                var moved = await RunAsync(async () =>
                {
                    await _maintenance.MoveAsync(store, destination, () => WriteStorePath(row.VolumeRoot, destination), progress, cancellation.Token, Waiting(task));

                    return true;
                });

                if (moved is null)
                {
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                _toasts.Show($"Stopped moving the store on {row.VolumeRoot}. It is still in {store.RootPath}.", ToastSeverity.Warning);

                return false;
            }
            finally
            {
                _saved = _settingsRepository.Snapshot();
                OnSettingEdited();
            }
        }

        await RefreshUsageAsync();

        return true;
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

    /// <summary>The saved store behind a row, never the one being typed.</summary>
    private ContentStore? FindStore(ContentStoreViewModel row)
    {
        return _configuredStores.GetValueOrDefault(row.VolumeRoot);
    }

    /// <summary>
    /// Runs one piece of housekeeping off the UI thread with the buttons held down, and turns a
    /// failure into a modal. A cancellation is let straight through.
    /// </summary>
    /// <returns>What the work answered, or null where it failed and the modal has said so.</returns>
    private async Task<Ran<T>?> RunAsync<T>(Func<Task<T>> work)
    {
        IsBusy = true;

        try
        {
            return new Ran<T>(await Task.Run(work));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Store housekeeping failed.");

            await _modalService.Show(ConfirmationModalViewModel.Refusal(
                "Could not finish",
                exception is UserFriendlyException friendly ? friendly.Describe() : "Try again."));

            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<Ran<T>?> RunAsync<T>(Func<T> work) => await RunAsync(() => Task.FromResult(work()));

    private sealed record Ran<T>(T Value);

    /// <summary>
    /// Puts one store operation on the shell strip for as long as it runs, so it stays tracked when
    /// somebody navigates away.
    /// </summary>
    private IBackgroundTask Announce(string title, Action? cancel = null)
    {
        return _backgroundTasks.Begin(title, cancel: cancel);
    }

    /// <summary>Shown only while the move is queued behind something using the same store.</summary>
    private static Action Waiting(IBackgroundTask task)
    {
        return () => task.Report("Waiting for an apply to finish");
    }

    private Task ReportAsync(string title, string message)
    {
        return _modalService.Show(ConfirmationModalViewModel.Notice(title, message));
    }

    private void OnServingVolumeChanged(object? sender, EventArgs e)
    {
        RefreshStores();
        OnSettingEdited();
    }

    /// <summary>
    /// One row per store this machine has, rebuilt whenever an assignment changes. Rows are cached
    /// by volume so that pointing a disk elsewhere and back does not discard a path or size the user
    /// typed.
    /// </summary>
    /// <remarks>
    /// Stores that serve nothing are listed too: a disk that held a game keeps its cache until it is
    /// freed or swept.
    /// </remarks>
    private void RefreshStores()
    {
        var settings = _settingsRepository.Snapshot();

        var servingVolumes = ModFolderVolumes
            .Select(x => x.ServingVolume)
            .Concat(settings.Stores.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Stores.Clear();

        foreach (var volume in servingVolumes)
        {
            if (!_storesByVolume.TryGetValue(volume, out var store))
            {
                var configured = settings.Stores.GetValueOrDefault(volume);

                store = new ContentStoreViewModel(
                    volume,
                    configured?.Path ?? ContentStoreSettings.GetDefaultPath(volume),
                    (configured?.MaxSizeBytes ?? ContentStoreSettings.DefaultMaxSizeBytes) / (double)_bytesPerGigabyte,
                    _filePickerService);

                store.Modified += OnSettingEdited;
                _storesByVolume[volume] = store;
            }

            store.Served = ModFolderVolumes
                .Where(x => string.Equals(x.ServingVolume, volume, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.VolumeRoot)
                .ToList();

            Stores.Add(store);
        }

        OnPropertyChanged(nameof(HasStores));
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
        _navigationLockService.SetLock(this, value);
    }

    private bool DiffersFromSaved()
    {
        return ModFolderVolumes.Any(x => string.Equals(x.ServingVolume, _saved.GetServingVolume(x.VolumeRoot), StringComparison.OrdinalIgnoreCase) is false)
            || Stores.Any(StoreDiffersFromSaved)
            || ImageCache.Path != _saved.ImageCache.Path
            || ToBytes(ImageCache.MaxSizeGigabytes) != _saved.ImageCache.MaxSizeBytes
            || DownloadLimit.Trim() != DescribeLimit(_saved.Transfers.DownloadBytesPerSecond)
            || UploadLimit.Trim() != DescribeLimit(_saved.Transfers.UploadBytesPerSecond)
            || BackgroundDownloadLimit.Trim() != DescribeLimit(_saved.Transfers.BackgroundDownloadBytesPerSecond)
            || DownloadAhead != _saved.DownloadAhead.Enabled
            || CloseToTray != _saved.Background.CloseToTray
            || NotifyDrift != _saved.Notifications.Drift
            || NotifyDriftOnGameStart != _saved.Notifications.DriftOnGameStart
            || NotifyCheckInReminders != _saved.Notifications.CheckInReminders
            || NotifyFinishedActions != _saved.Notifications.FinishedActions
            || NotifyFriendActivity != _saved.Notifications.FriendActivity
            || StartWithWindows != (_autostart.State is AutostartState.On);
    }

    /// <summary>Compared against what a store with no saved entry is given, which is what the row starts from.</summary>
    private bool StoreDiffersFromSaved(ContentStoreViewModel store)
    {
        var saved = _saved.Stores.GetValueOrDefault(store.VolumeRoot);

        return StorePathDiffersFromSaved(store)
            || ToBytes(store.MaxSizeGigabytes) != (saved?.MaxSizeBytes ?? ContentStoreSettings.DefaultMaxSizeBytes);
    }

    /// <inheritdoc cref="StoreDiffersFromSaved"/>
    private bool StorePathDiffersFromSaved(ContentStoreViewModel store)
        => store.Path != (_saved.Stores.GetValueOrDefault(store.VolumeRoot)?.Path ?? ContentStoreSettings.GetDefaultPath(store.VolumeRoot));

    private static long ToBytes(double gigabytes)
    {
        return (long)(gigabytes * _bytesPerGigabyte);
    }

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

        if (string.IsNullOrWhiteSpace(ImageCache.Path))
        {
            errors.Add("The image cache needs a folder.");
        }
        if (ImageCache.MaxSizeGigabytes <= 0)
        {
            errors.Add("The image cache needs a maximum size.");
        }

        AddLimitError(errors, "download", DownloadLimit);
        AddLimitError(errors, "upload", UploadLimit);
        AddLimitError(errors, "download ahead", BackgroundDownloadLimit);

        return errors;
    }

    private static void AddLimitError(List<string> errors, string direction, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var megabits) is false ||
            megabits < TransferRate.MinimumMegabits)
        {
            errors.Add(
                $"The {direction} limit must be at least {TransferRate.MinimumMegabits} Mbit/s, or empty for no limit.");
        }
    }

    /// <summary>Null for empty, which is no limit. Only called once validation has passed.</summary>
    private static long? ParseLimit(string text)
    {
        return string.IsNullOrWhiteSpace(text)
            ? null
            : TransferRate.ToBytesPerSecond(double.Parse(text, NumberStyles.Float, CultureInfo.CurrentCulture));
    }

    private static string DescribeLimit(long? bytesPerSecond)
    {
        return bytesPerSecond is long rate
            ? TransferRate.ToMegabits(rate).ToString("0.#", CultureInfo.CurrentCulture)
            : string.Empty;
    }

    partial void OnDownloadLimitChanged(string value) => OnSettingEdited();

    partial void OnUploadLimitChanged(string value) => OnSettingEdited();

    partial void OnBackgroundDownloadLimitChanged(string value) => OnSettingEdited();

    partial void OnDownloadAheadChanged(bool value) => OnSettingEdited();

    partial void OnCloseToTrayChanged(bool value) => OnSettingEdited();

    partial void OnNotifyDriftChanged(bool value) => OnSettingEdited();

    partial void OnNotifyDriftOnGameStartChanged(bool value) => OnSettingEdited();

    partial void OnNotifyCheckInRemindersChanged(bool value) => OnSettingEdited();

    partial void OnNotifyFinishedActionsChanged(bool value) => OnSettingEdited();

    partial void OnNotifyFriendActivityChanged(bool value) => OnSettingEdited();

    partial void OnStartWithWindowsChanged(bool value) => OnSettingEdited();

    /// <summary>
    /// Writes the start-with-Windows choice to the registry, if it is a change.
    /// </summary>
    /// <remarks>
    /// <b>A refusal is reported, not thrown.</b> A locked-down machine can stop a user writing to their
    /// own Run key, and the rest of what was just saved is still saved - the box simply goes back to what
    /// Windows says, so the page does not go on claiming something that is not true.
    /// </remarks>
    private async Task ApplyAutostartAsync()
    {
        var isOn = _autostart.State is AutostartState.On;

        if (_autostart.IsAvailable is false || StartWithWindows == isOn)
        {
            return;
        }

        try
        {
            if (StartWithWindows)
            {
                _autostart.Enable();
            }
            else
            {
                _autostart.Disable();
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            await ReportAsync(
                "Could not change start with Windows",
                "Other settings were saved.");
        }

        StartWithWindows = _autostart.State is AutostartState.On;

        // The note reads the state, and the state just changed.
        OnPropertyChanged(nameof(AutostartNote));
    }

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
}
