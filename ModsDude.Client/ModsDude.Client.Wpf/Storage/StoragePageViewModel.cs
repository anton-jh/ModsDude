using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Storage;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Sidebar;
using ModsDude.Client.Wpf.Shell.Toasts;
using System.Collections.ObjectModel;

namespace ModsDude.Client.Wpf.Storage;

/// <summary>
/// Where disk space goes in each content store, and the actions that give it back.
/// </summary>
/// <remarks>
/// Each store is measured again shortly after a blob lands in or leaves it, after a mod folder is
/// applied (which changes what is shared), and after profiles change (which changes what is needed).
/// </remarks>
public sealed partial class StoragePageViewModel : PageViewModel, IDisposable
{
    private readonly IContentStoreMaintenance _maintenance;
    private readonly IStoreUsageService _usage;
    private readonly IContentStoreChanges _storeChanges;
    private readonly IModSyncService _sync;
    private readonly IProfileStore _profiles;
    private readonly IModalService _modals;
    private readonly IToastService _toasts;
    private readonly IBackgroundTaskReporter _backgroundTasks;
    private readonly IErrorReporter _errors;


    public StoragePageViewModel(
        IContentStoreMaintenance maintenance,
        IStoreUsageService usage,
        IContentStoreChanges storeChanges,
        IModSyncService sync,
        IProfileStore profiles,
        IModalService modals,
        IToastService toasts,
        IBackgroundTaskReporter backgroundTasks,
        IErrorReporter errors,
        TimeProvider time,
        ILogger<StoragePageViewModel> logger,
        IAsyncRelayCommand back)
    {
        _maintenance = maintenance;
        _usage = usage;
        _storeChanges = storeChanges;
        _sync = sync;
        _profiles = profiles;
        _modals = modals;
        _toasts = toasts;
        _backgroundTasks = backgroundTasks;
        _errors = errors;
        BackCommand = back;

        Stores = [.. maintenance.GetStores().Select(x => new StoreUsageViewModel(x, usage, backgroundTasks, errors, time, logger))];

        _storeChanges.Changed += OnStoreChanged;
        _sync.ModFolderChanged += OnModFolderChanged;
        _profiles.Changed += OnProfilesChanged;
        _profiles.Reread += OnProfilesChanged;
    }


    public IAsyncRelayCommand BackCommand { get; }

    public ObservableCollection<StoreUsageViewModel> Stores { get; }

    public bool HasNoStores => Stores.Count == 0;


    [RelayCommand]
    private async Task FreeUnused(StoreUsageViewModel row)
    {
        if (row.Report is not { IsAttributed: true } report)
        {
            return;
        }

        var lines = report.Rows
            .Where(x => x.Bucket.IsUnused() && x.OwnBytes > 0)
            .Select(DescribeLoss)
            .ToList();

        if (report.Scan.TemporaryBytes > 0)
        {
            lines.Add($"Temporary files · {ByteSize.Describe(report.Scan.TemporaryBytes)}");
        }

        var confirmation = new ConfirmLossModalViewModel(
            $"Free {ByteSize.Describe(report.UnusedBytes + report.Scan.TemporaryBytes)} on {row.VolumeRoot}?",
            "These files are deleted from the store. Files in a repo download again when needed.",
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

        var total = report.Unused.Count;
        var progress = new Progress<int>(deleted => task.Report(null, deleted, total, $"{deleted} of {total} files"));

        var result = await RunAsync(
            row,
            $"freeing space in the store on {row.VolumeRoot}",
            () => _usage.FreeUnusedAsync(row.Store, progress, cancellation.Token, Waiting(task)),
            $"Stopped freeing space on {row.VolumeRoot}");

        if (result is null)
        {
            return;
        }

        var freed = $"Freed {ByteSize.Describe(result.BytesFreed)} on {row.VolumeRoot}";

        _toasts.Show(
            result.Failed > 0 ? $"{freed}. {Files(result.Failed, "file")} in use {(result.Failed == 1 ? "was" : "were")} not removed." : freed,
            result.Failed > 0 ? ToastSeverity.Warning : ToastSeverity.Info);
    }

    /// <summary>Reads every file in a store and drops the ones that are no longer what their name says.</summary>
    [RelayCommand]
    private async Task Verify(StoreUsageViewModel row)
    {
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
            () => _maintenance.VerifyAsync(row.Store, progress, cancellation.Token, Waiting(task)),
            $"Stopped verifying the store on {row.VolumeRoot}");

        if (verification is not null)
        {
            await ReportVerificationAsync(row, verification);
        }
    }

    /// <summary>Sends the files sync rescued into this store to the Recycle Bin.</summary>
    [RelayCommand]
    private async Task EmptyQuarantine(StoreUsageViewModel row)
    {
        var confirmation = new ConfirmationModalViewModel(
            "Move the rescued files to the Recycle Bin?",
            $"The files in {row.Store.QuarantinePath} are not in any repo. They are gone once the Recycle Bin is emptied.",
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
            async () => new Recycled(await _maintenance.RecycleQuarantineAsync(row.Store, cancellation.Token, Waiting(task))),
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
                $"The rescued files are still in {row.Store.QuarantinePath}."));
        }
    }

    public void Dispose()
    {
        _storeChanges.Changed -= OnStoreChanged;
        _sync.ModFolderChanged -= OnModFolderChanged;
        _profiles.Changed -= OnProfilesChanged;
        _profiles.Reread -= OnProfilesChanged;

        foreach (var store in Stores)
        {
            store.Dispose();
        }
    }


    protected override void Init()
    {
        foreach (var store in Stores)
        {
            _ = store.MeasureAsync();
        }
    }


    /// <summary>
    /// Runs one action on a store with its buttons disabled. A failure shows the error modal; a cancel
    /// shows a toast. The work carries on if the page is left, tracked in the progress strip.
    /// </summary>
    /// <returns>What the work answered, or null where it failed or was cancelled.</returns>
    private async Task<T?> RunAsync<T>(StoreUsageViewModel row, string context, Func<Task<T>> work, string stoppedMessage)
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
    private async Task ReportVerificationAsync(StoreUsageViewModel row, StoreVerificationReport report)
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

    private void OnStoreChanged(string storeRoot)
    {
        foreach (var store in Stores.Where(x => FileSystemHelper.ArePathsEqual(x.Store.RootPath, storeRoot)))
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

    private static string Files(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

    private sealed record Recycled(long? Bytes);


    public sealed class Factory(IServiceProvider serviceProvider)
    {
        public StoragePageViewModel Create(IAsyncRelayCommand back)
            => ActivatorUtilities.CreateInstance<StoragePageViewModel>(serviceProvider, back);
    }
}
