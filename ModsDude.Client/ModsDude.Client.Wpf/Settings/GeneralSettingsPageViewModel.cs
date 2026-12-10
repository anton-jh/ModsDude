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
using ModsDude.Client.Core.Transfers;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Toasts;
using ModsDude.Client.Wpf.Shell.Updates;
using System.Globalization;
using System.IO;

namespace ModsDude.Client.Wpf.Settings;

/// <summary>
/// The settings that are not about content stores: the image cache, transfers, the app in the
/// background, notifications and updates. The stores are on the Storage page beside it.
/// </summary>
/// <remarks>
/// Emptying the image cache acts on what is saved, not on what is typed, so it is disabled while there
/// are unsaved edits.
/// </remarks>
public partial class GeneralSettingsPageViewModel
    : PageViewModel, IDisposable
{
    private const long _bytesPerGigabyte = 1024L * 1024 * 1024;

    private readonly IClientSettingsRepository _settingsRepository;
    private readonly IModImageCache _imageCache;
    private readonly INavigationLockService _navigationLockService;
    private readonly IModalService _modalService;
    private readonly IToastService _toasts;
    private readonly TransferLimits _transferLimits;
    private readonly IAutostartService _autostart;
    private readonly IAppUpdater _updater;
    private readonly IAppLifetime _lifetime;
    private readonly ILogger<GeneralSettingsPageViewModel> _logger;

    /// <summary>The settings as last written, which every edit is compared against.</summary>
    private ClientSettings _saved;


    public GeneralSettingsPageViewModel(
        IClientSettingsRepository settingsRepository,
        IModImageCache imageCache,
        IFilePickerService filePickerService,
        IModalService modalService,
        IToastService toasts,
        INavigationLockService navigationLockService,
        TransferLimits transferLimits,
        IAutostartService autostart,
        IAppUpdater updater,
        IAppLifetime lifetime,
        ILogger<GeneralSettingsPageViewModel> logger)
    {
        _lifetime = lifetime;
        _logger = logger;
        _settingsRepository = settingsRepository;
        _imageCache = imageCache;
        _modalService = modalService;
        _toasts = toasts;
        _navigationLockService = navigationLockService;
        _transferLimits = transferLimits;
        _autostart = autostart;
        _updater = updater;
        _updater.Changed += OnUpdaterChanged;

        var settings = settingsRepository.Snapshot();
        _saved = settings;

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
    }


    public ImageCacheViewModel ImageCache { get; }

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

        var previousImageCache = _saved.ImageCache.Path;

        _settingsRepository.Update(settings =>
        {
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

        await MeasureImageCacheAsync();
    }

    /// <summary>
    /// Empties the machine's image cache. Costs re-fetching thumbnails and nothing else, so it is
    /// the one of these that does not ask first.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanManage))]
    public async Task EmptyImageCache()
    {
        IsBusy = true;

        long reclaimed;

        try
        {
            reclaimed = await Task.Run(() => _imageCache.Clear());
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Emptying the image cache failed.");

            await _modalService.Show(ConfirmationModalViewModel.Refusal(
                "Could not empty the image cache",
                exception is UserFriendlyException friendly ? friendly.Describe() : "Try again."));

            return;
        }
        finally
        {
            IsBusy = false;
        }

        _toasts.Show($"Emptied the image cache and freed {ByteSize.Describe(reclaimed)}");

        await MeasureImageCacheAsync();
    }

    public void Dispose()
    {
        _updater.Changed -= OnUpdaterChanged;

        ImageCache.Modified -= OnSettingEdited;

        _navigationLockService.ReleaseLock(this);
    }


    protected override Task InitAsync()
    {
        return MeasureImageCacheAsync();
    }


    /// <summary>Counts what the image cache holds, off the UI thread.</summary>
    private async Task MeasureImageCacheAsync()
    {
        var imageCache = ImageCache;

        await Task.Run(() => imageCache.Usage = _imageCache.Measure());
    }

    private Task ReportAsync(string title, string message)
    {
        return _modalService.Show(ConfirmationModalViewModel.Notice(title, message));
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
        return ImageCache.Path != _saved.ImageCache.Path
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

    private static long ToBytes(double gigabytes)
    {
        return (long)(gigabytes * _bytesPerGigabyte);
    }

    private List<string> GetValidationErrors()
    {
        var errors = new List<string>();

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
}
