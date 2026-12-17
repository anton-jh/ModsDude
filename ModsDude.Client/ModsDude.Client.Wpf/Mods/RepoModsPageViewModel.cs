using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shared.Behaviors;
using ModsDude.Client.Wpf.Shell.BackgroundTasks;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Sidebar;
using ModsDude.Client.Wpf.Shell.Toasts;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;

namespace ModsDude.Client.Wpf.Mods;

/// <summary>
/// The repo's mods: what it holds, searchable, and the few things that can be done to a version that
/// is already registered - reorder a mod's versions, hide or delete a version or a whole mod, and
/// delete a picked set of unused versions in one go.
/// </summary>
/// <remarks>
/// <b>Nothing is imported here.</b> The profile's mod list editor registers whatever its draft pins
/// that the repo does not yet hold, as part of the save, so this page has no sources and no disk scan:
/// it reads the repo and nothing else.
/// </remarks>
public partial class RepoModsPageViewModel : PageViewModel, IDisposable
{
    private readonly Repo _repo;
    private readonly ModCatalog _catalog;
    private readonly ModListItemViewModel.Factory _itemFactory;
    private readonly IModalService _modalService;
    private readonly IErrorReporter _errorReporter;
    private readonly IShellNavigationService _shellNavigation;
    private readonly IModsClient _modsClient;
    private readonly IBackgroundTaskReporter _backgroundTasks;
    private readonly IToastService _toasts;

    /// <summary>What the server accepts in one request to hide or show versions.</summary>
    private const int _maximumHiddenPerRequest = 500;

    private readonly CancellationTokenSource _cancellation = new();
    private readonly ModRowActions _rowActions;

    /// <summary>The toast that can undo the last hide or unhide. Taken down once another change or leaving the page makes it stale.</summary>
    private IToast? _undoToast;

    /// <summary>What the repo holds, rebuilt from the catalog.</summary>
    private IReadOnlyList<ModListItemViewModel> _registered = [];


    public RepoModsPageViewModel(
        Repo repo,
        ModCatalog.Factory catalogFactory,
        ModListItemViewModel.Factory itemFactory,
        IModalService modalService,
        IErrorReporter errorReporter,
        IShellNavigationService shellNavigation,
        IModsClient modsClient,
        IBackgroundTaskReporter backgroundTasks,
        IToastService toasts)
    {
        _repo = repo;
        _itemFactory = itemFactory;
        _modalService = modalService;
        _errorReporter = errorReporter;
        _shellNavigation = shellNavigation;
        _modsClient = modsClient;
        _backgroundTasks = backgroundTasks;
        _toasts = toasts;

        // The page owns the catalog and disposes it. No source is ever switched on, so it reads the
        // repo and touches no disk.
        _catalog = catalogFactory.Create(repo);
        SearchCompleter = new ModSearchCompleter(_catalog.Attributes);

        // A guest can read the catalog - every GET here is theirs - but everything that writes to the
        // repo needs Member. The commands refuse, and the note is what the refused buttons say.
        CanModify = repo.MembershipLevel >= RepoMembershipLevel.Member;
        ModifyRestriction = CanModify
            ? null
            : "Guests cannot change mods";

        _rowActions = new ModRowActions(
            ReorderVersionsCommand,
            DeleteVersionCommand,
            DeleteModCommand,
            ToggleVersionHiddenCommand,
            ToggleModHiddenCommand,
            ModifyRestriction);

        // Enter and a double click do nothing: deleting is the only thing a selection is for here,
        // and it is not something a stray keypress should start.
        Selection = new ModListSelection(
            () => RepoView, () => _registered, _ => { }, "Delete", DescribeDelete, CanPick);

        Selection.Changed += DeleteSelectedCommand.NotifyCanExecuteChanged;

        RepoName = repo.Name;
    }


    public string RepoName { get; }

    /// <summary>
    /// Whether this user may write to the repo's mods. The page itself is open to a guest - browsing
    /// the catalog, searching it and filtering it are all theirs - and only reordering, hiding and
    /// deleting are refused.
    /// </summary>
    public bool CanModify { get; }

    /// <summary>Why those are refused, shown on the page. Null where they are not.</summary>
    public string? ModifyRestriction { get; }

    /// <summary>
    /// The versions picked for deletion. Only unused ones can be picked - a delete of anything else
    /// would be refused - so a selection here is always one the server should accept.
    /// </summary>
    public ModListSelection Selection { get; }

    /// <summary>A batch delete is running. It reports to the progress strip, not to the page.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteModCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReorderVersionsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleVersionHiddenCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleModHiddenCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoHiddenCommand))]
    private bool _isDeleting;

    /// <summary>The repo's mods, filtered by the search and the unused and hidden toggles.</summary>
    [ObservableProperty]
    private ICollectionView? _repoView;

    [ObservableProperty]
    private bool _isLoading = true;

    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary><see cref="SearchText"/>, read once per keystroke rather than once per row.</summary>
    private ModSearchQuery _searchQuery = ModSearchQuery.Empty;

    /// <summary>What the search box offers on Ctrl+Space. Its values follow every reload.</summary>
    public ModSearchCompleter SearchCompleter { get; }

    /// <summary>
    /// Narrows the list to what a delete would be accepted for: registered here, and pinned by none
    /// of this repo's profiles.
    /// </summary>
    [ObservableProperty]
    private bool _unusedOnly;

    /// <summary>Whether hidden versions are listed too. They are left out otherwise.</summary>
    [ObservableProperty]
    private bool _showHidden;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepoCountText))]
    [NotifyPropertyChangedFor(nameof(HasVisibleRepoMods))]
    private int _repoCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepoCountText))]
    [NotifyPropertyChangedFor(nameof(HasRepoMods))]
    private int _repoTotal;


    public bool HasRepoMods => RepoTotal > 0;
    public bool HasVisibleRepoMods => RepoCount > 0;

    public string RepoCountText => Describe(RepoCount, RepoTotal);

    /// <summary>
    /// What the whole repo holds, in the numbers somebody managing it asks for: versions, mods and bytes.
    /// Its own line rather than part of the count beside the search, because the count narrows with the
    /// search and this does not - what a repo costs to keep is not a fact about what is being looked at.
    /// </summary>
    public string StatisticsText => _statistics.Count == 0 ? "" : string.Join(" · ", _statistics);

    public bool HasStatistics => _statistics.Count > 0;

    private IReadOnlyList<string> _statistics = [];


    [RelayCommand]
    private async Task Refresh()
    {
        await ReloadAsync();
    }


    #region Managing what the repo holds

    /// <summary>
    /// The manual reorder - the backstop for an order that is wrong for reasons optimistic
    /// concurrency cannot catch, such as a comparer that guessed badly or an arbitration someone
    /// regrets. The same control the arbitration modal uses, over the same operation.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanModifyNow))]
    private async Task ReorderVersions(ModListItemViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var versions = _registered
            .Where(x => x.Mod.ModId == row.Mod.ModId)
            .OrderBy(x => x.Mod.SequenceNumber)
            .Select(x => x.Mod.VersionId)
            .ToList();

        var modal = new ModVersionReorderModalViewModel(row.Name, _repo.Id, row.Mod.ModId, versions, _modsClient);

        await _modalService.Show(modal);

        if (modal.Saved)
        {
            await ReloadAfterServerChangeAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifyNow))]
    private async Task DeleteVersion(ModListItemViewModel? row)
    {
        if (row is null || row.IsOnServer is false)
        {
            return;
        }

        var confirmation = new ConfirmationModalViewModel(
            "Really?",
            $"Delete version '{row.Version}' of '{row.Name}' and its file from the repo?\n"
                + "This cannot be undone.",
            IconKind.Warning,
            "Delete",
            "Cancel");

        await _modalService.Show(confirmation);

        if (confirmation.Result is false)
        {
            return;
        }

        try
        {
            await _modsClient.DeleteModVersionV1Async(_repo.Id, row.Id, row.Version, _cancellation.Token);
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.ModInUse)
        {
            var hide = await ShowPinsAsync(
                $"Version '{row.Version}' of '{row.Name}'",
                ct => _modsClient.GetModVersionPinsV1Async(_repo.Id, row.Id, row.Version, ct),
                $"A profile uses version '{row.Version}' of '{row.Name}'. Remove it from that profile first.",
                canHide: row.IsHidden is false);

            if (hide)
            {
                await SetHiddenAsync(new HiddenChange([row.Mod], Hidden: true, $"version '{row.Version}' of '{row.Name}'"));
            }

            return;
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.CannotDeleteOnlyModVersion)
        {
            // A mod with no versions is not a state anything else in the system can represent, which
            // is why removing the last one is its own action rather than the same one again.
            await ShowRefusal("Only version",
                $"'{row.Name}' has no other version. Delete the mod instead.");

            return;
        }

        await ReloadAfterServerChangeAsync();
    }

    [RelayCommand(CanExecute = nameof(CanModifyNow))]
    private async Task DeleteMod(ModListItemViewModel? row)
    {
        if (row is null || row.IsOnServer is false)
        {
            return;
        }

        var versionCount = _registered.Count(x => x.Mod.ModId == row.Mod.ModId);

        var confirmation = new ConfirmationModalViewModel(
            "Really?",
            $"Delete '{row.Name}' with all {versionCount} versions and their files from the repo?\n"
                + "This cannot be undone.",
            IconKind.Warning,
            "Delete",
            "Cancel");

        await _modalService.Show(confirmation);

        if (confirmation.Result is false)
        {
            return;
        }

        try
        {
            await _modsClient.DeleteModV1Async(_repo.Id, row.Id, _cancellation.Token);
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.ModInUse)
        {
            var hide = await ShowPinsAsync(
                $"'{row.Name}'",
                ct => _modsClient.GetModPinsV1Async(_repo.Id, row.Id, ct),
                $"A profile uses '{row.Name}'. Remove it from that profile first.",
                canHide: row.IsModHidden is false);

            if (hide)
            {
                await SetHiddenAsync(new HiddenChange([.. VersionsOf(row).Where(x => x.IsHidden is false)], Hidden: true, $"'{row.Name}'"));
            }

            return;
        }

        await ReloadAfterServerChangeAsync();
    }

    [RelayCommand(CanExecute = nameof(CanModifyNow))]
    private async Task ToggleVersionHidden(ModListItemViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        await SetHiddenAsync(new HiddenChange([row.Mod], row.IsHidden is false, $"version '{row.Version}' of '{row.Name}'"));
    }

    /// <summary>Hides every version of the row's mod, or shows them all again where every one is hidden.</summary>
    [RelayCommand(CanExecute = nameof(CanModifyNow))]
    private async Task ToggleModHidden(ModListItemViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var hidden = row.IsModHidden is false;
        var versions = VersionsOf(row).Where(x => x.IsHidden != hidden).ToList();

        await SetHiddenAsync(new HiddenChange(versions, hidden, $"'{row.Name}'"));
    }

    /// <summary>A change to which versions are hidden, and how a toast names it.</summary>
    public sealed record HiddenChange(IReadOnlyList<CatalogModVersion> Versions, bool Hidden, string What);

    /// <summary>
    /// Hides or shows versions for everyone in the repo, then reloads and says so in a toast that can
    /// undo it. The request sets a state, so repeating it is harmless.
    /// </summary>
    private async Task SetHiddenAsync(HiddenChange change)
    {
        if (change.Versions.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var chunk in change.Versions.Chunk(_maximumHiddenPerRequest))
            {
                await _modsClient.SetModsHiddenV1Async(
                    _repo.Id,
                    new SetModsHiddenRequest
                    {
                        Versions = [.. chunk.Select(x => new ModVersionRefDto { ModId = x.ModId.Value, VersionId = x.VersionId.Value })],
                        Hidden = change.Hidden
                    },
                    _cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // The page is gone. The next visit reads the repo afresh.
            return;
        }
        catch (Exception exception)
        {
            await _errorReporter.ShowAsync(exception, change.Hidden ? "hiding mod versions" : "unhiding mod versions");
            await ReloadAfterServerChangeAsync();

            return;
        }

        await ReloadAfterServerChangeAsync();

        var undo = change with { Hidden = change.Hidden is false };

        _undoToast?.Dismiss();
        _undoToast = _toasts.Show(
            change.Hidden ? $"Hid {change.What}" : $"Unhid {change.What}",
            ToastSeverity.Info,
            new ToastAction("Undo", () => UndoHiddenCommand.Execute(undo)));
    }

    [RelayCommand(CanExecute = nameof(CanModifyNow))]
    private Task UndoHidden(HiddenChange change) => SetHiddenAsync(change);

    /// <summary>Every version the page holds of the row's mod.</summary>
    private List<CatalogModVersion> VersionsOf(ModListItemViewModel row)
        => [.. _registered.Where(x => x.Mod.ModId == row.Mod.ModId).Select(x => x.Mod)];

    /// <summary>
    /// Deletes the picked versions, one call each - except where every version of a mod is picked,
    /// which deletes the mod in one call instead. The server refuses to take a mod's last version on
    /// its own, and a mod with none is not something anything else could represent.
    /// </summary>
    /// <remarks>
    /// Reports to the progress strip rather than the page, and on a token of its own rather than the
    /// page's: the strip outlives the page, so leaving the page is not a reason to stop, and the
    /// strip's Cancel is. Only unused versions can be picked, so a refusal here means a profile took
    /// one up after the list was read - the refused ones are skipped and named at the end.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
    private async Task DeleteSelected()
    {
        // Only what the user can see goes: a version picked under an earlier search is not part of this one.
        Selection.DeselectNotShown();

        var picked = Selection.Picked().OfType<ModListItemViewModel>().ToList();

        if (picked.Count == 0)
        {
            return;
        }

        var steps = PlanDelete(picked);

        var confirmation = new ConfirmLossModalViewModel(
            $"Delete {Versions(picked.Count)} from the repo?",
            "Their files are deleted too. This cannot be undone.",
            [.. steps
                .Select(x => x.WholeMod ? $"{x.Row.Name} · all versions" : $"{x.Row.Name} {x.Row.Version}")
                .Order(StringComparer.CurrentCultureIgnoreCase)],
            DescribeDelete(picked),
            "Cancel");

        await _modalService.Show(confirmation);

        if (confirmation.Choice is not ConfirmLossChoice.Confirm)
        {
            return;
        }

        IsDeleting = true;

        var refused = new List<DeleteStep>();
        Exception? failure = null;

        using var stop = new CancellationTokenSource();

        try
        {
            using var task = _backgroundTasks.Begin($"Deleting {Versions(picked.Count)} from '{RepoName}'", cancel: stop.Cancel);

            var done = 0;

            foreach (var step in steps)
            {
                task.Report(step.Row.Name, done, picked.Count);

                try
                {
                    if (step.WholeMod)
                    {
                        await _modsClient.DeleteModV1Async(_repo.Id, step.Row.Id, stop.Token);
                    }
                    else
                    {
                        await _modsClient.DeleteModVersionV1Async(_repo.Id, step.Row.Id, step.Row.Version, stop.Token);
                    }
                }
                catch (ApiException<CustomProblemDetails> exception)
                    when (exception.Result.Type is ProblemType.ModInUse or ProblemType.CannotDeleteOnlyModVersion)
                {
                    refused.Add(step);
                }

                done += step.Versions;
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled from the strip. What was deleted stays deleted; the reload below shows it.
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            IsDeleting = false;
        }

        if (_cancellation.IsCancellationRequested)
        {
            // The page is gone, and its catalog with it. The next visit reads the repo afresh.
            if (failure is not null)
            {
                _errorReporter.Record(failure, "deleting mod versions");
            }

            return;
        }

        await ReloadAfterServerChangeAsync();

        if (failure is not null)
        {
            await _errorReporter.ShowAsync(failure, "deleting mod versions");
        }
        else if (refused.Count > 0)
        {
            await OfferToHideRefusedAsync(refused);
        }
    }

    /// <summary>
    /// Names what a batch delete had to keep, and offers to hide what of it is not hidden yet. Hiding
    /// is what somebody tidying the list was after, and in-use versions can never be deleted from here.
    /// </summary>
    private async Task OfferToHideRefusedAsync(IReadOnlyList<DeleteStep> refused)
    {
        var names = refused
            .Select(x => x.WholeMod ? x.Row.Name : $"{x.Row.Name} {x.Row.Version}")
            .Order(StringComparer.CurrentCultureIgnoreCase);
        var title = "Some were not deleted";
        var message = "Now in use:\n" + string.Join("\n", names);

        var unhidden = refused
            .SelectMany(x => x.WholeMod ? VersionsOf(x.Row) : [x.Row.Mod])
            .Where(x => x.IsHidden is false)
            .ToList();

        if (unhidden.Count == 0)
        {
            await ShowRefusal(title, message);

            return;
        }

        var offer = new ConfirmationModalViewModel(title, message, IconKind.Warning, "Hide them", "Close");

        await _modalService.Show(offer);

        if (offer.Result)
        {
            await SetHiddenAsync(new HiddenChange(unhidden, Hidden: true, Versions(unhidden.Count)));
        }
    }

    [RelayCommand]
    private void SelectAllShown() => Selection.SelectAllShown();

    [RelayCommand]
    private void ClearSelection() => Selection.ClearSelection();

    [RelayCommand]
    private void DeselectNotShown() => Selection.DeselectNotShown();

    private bool CanDeleteSelected() => CanModifyNow && Selection.HasSelection;

    /// <summary>Whether a change to the repo's mods may start now: not while a batch delete is changing them.</summary>
    private bool CanModifyNow => CanModify && IsDeleting is false;

    /// <summary>One call a batch delete makes, and how many of the picked versions it takes.</summary>
    private sealed record DeleteStep(ModListItemViewModel Row, int Versions, bool WholeMod);

    private List<DeleteStep> PlanDelete(IReadOnlyList<ModListItemViewModel> picked)
    {
        var held = _registered
            .GroupBy(x => x.Mod.ModId)
            .ToDictionary(x => x.Key, x => x.Count());

        var steps = new List<DeleteStep>();

        foreach (var mod in picked.GroupBy(x => x.Mod.ModId))
        {
            var versions = mod.ToList();

            if (versions.Count == held[mod.Key])
            {
                steps.Add(new DeleteStep(versions[0], versions.Count, WholeMod: true));
            }
            else
            {
                steps.AddRange(versions.Select(x => new DeleteStep(x, 1, WholeMod: false)));
            }
        }

        return steps;
    }

    private static string DescribeDelete(IReadOnlyList<ISelectableRow> picked)
        => $"Delete {Versions(picked.Count)}";

    /// <summary>Only what a delete would be accepted for, and only for somebody allowed to delete.</summary>
    private bool CanPick(ISelectableRow row)
        => CanModify && row is ModListItemViewModel { Mod.IsUnused: true };

    private static string Versions(int count) => count == 1 ? "1 version" : $"{count:N0} versions";

    private Task ShowRefusal(string title, string message)
    {
        return _modalService.Show(ConfirmationModalViewModel.Refusal(title, message));
    }

    /// <summary>
    /// Turns "a profile pins it" into the profiles and revisions that actually do, each a link
    /// into the history where it can be pruned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asked only once the delete has been refused. The server and the foreign key decide; this is
    /// the difference between a wall and a next step, and paying for it before every delete would
    /// mean querying the whole dependency graph to tell somebody nothing was wrong.
    /// </para>
    /// <para>
    /// <paramref name="fallback"/> is the plain refusal, for the case where the follow-up
    /// read fails or comes back empty - a race with somebody else's edit. Being told less is better
    /// than being told nothing after a delete that visibly did not happen.
    /// </para>
    /// <para>
    /// Either way the user is offered to hide it instead, where <paramref name="canHide"/>. Returns
    /// whether they took that.
    /// </para>
    /// </remarks>
    private async Task<bool> ShowPinsAsync(
        string what,
        Func<CancellationToken, Task<ModPinsDto>> fetch,
        string fallback,
        bool canHide)
    {
        ModPinsDto? pins = null;

        try
        {
            pins = await fetch(_cancellation.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _errorReporter.Record(exception, "reading what depends on a mod");
        }

        if (pins is null || pins.Profiles.Any() is false)
        {
            var refusal = canHide
                ? new ConfirmationModalViewModel("Still in use", fallback, IconKind.Warning, "Hide", "Close")
                : ConfirmationModalViewModel.Refusal("Still in use", fallback);

            await _modalService.Show(refusal);

            return canHide && refusal.Result;
        }

        var modal = new ModPinsModalViewModel(what, pins, GoToRevisionAsync, canHide);

        await _modalService.Show(modal);

        return modal.HideChosen;
    }

    private Task<bool> GoToRevisionAsync(Guid profileId, int revision)
        => _shellNavigation.GoToAsync(_repo.Id, new RepoDestination.ProfileHistory(profileId, revision, CompareWith: null));

    private async Task ReloadAfterServerChangeAsync()
    {
        _catalog.RefreshRegisteredMods();
        _catalog.RefreshUsage();

        await ReloadAsync();
    }

    #endregion


    /// <summary>
    /// Called when the user navigates away. Stops this page waiting on the catalog.
    /// </summary>
    public void Dispose()
    {
        // Deliberately not disposed: the wait may still be inside the token's registration, and
        // disposing a source out from under that is not safe. Nothing here holds a wait handle,
        // so letting it be collected costs nothing.
        _cancellation.Cancel();

        _undoToast?.Dismiss();
        _catalog.Dispose();
    }

    /// <summary>
    /// A cancelled load is the expected outcome of navigating away, not something to show the user
    /// an error modal about.
    /// </summary>
    protected override void OnInitFailed(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return;
        }

        base.OnInitFailed(ex);
    }


    protected override Task InitAsync()
        => LoadAsync();


    private async Task ReloadAsync()
    {
        IsLoading = true;

        try
        {
            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // Navigating away mid-reload.
        }
        finally
        {
            // Publish clears this on the way through; the finally is for the paths that never reach
            // it, so a failed reload does not leave the list claiming to still be reading.
            IsLoading = false;
        }
    }

    private async Task LoadAsync()
    {
        var snapshot = await _catalog.GetAsync(_cancellation.Token);

        // The rows and the collection views are WPF-facing, and this may well have arrived on a
        // thread-pool thread.
        await Application.Current.Dispatcher.InvokeAsync(() => Publish(snapshot));
    }

    private void Publish(ModCatalogSnapshot snapshot)
    {
        SearchCompleter.SetCatalogValues(snapshot.Versions.SelectMany(x => x.Attributes));

        _registered = [.. snapshot.Versions
            .Where(x => x.IsOnServer)
            .OrderBy(x => x.Name, NaturalOrder.Comparer)
            // Two different mods can carry one display name, and their sequence numbers say nothing
            // about each other - so the id separates them before either is read.
            .ThenBy(x => x.ModId.Value, StringComparer.Ordinal)
            // The repo's arbitrated order, not one re-derived from the version strings: re-deriving it
            // here would be a second opinion, free to disagree with the one the whole repo shares.
            .ThenBy(x => x.SequenceNumber ?? int.MaxValue)
            .Select(CreateRow)];

        foreach (var mod in _registered.GroupBy(x => x.Mod.ModId))
        {
            var allHidden = mod.All(x => x.IsHidden);

            foreach (var row in mod)
            {
                row.IsModHidden = allHidden;
            }
        }

        // Rebuilt rather than refreshed, because the list behind it is replaced wholesale - adding a
        // couple of thousand rows to a bound observable collection one at a time is a couple of
        // thousand layout passes.
        var view = CollectionViewSource.GetDefaultView(new ObservableCollection<ModListItemViewModel>(_registered));
        view.Filter = x => x is ModListItemViewModel row && Passes(row);

        RepoView = view;

        _statistics = DescribeRepo(_registered);
        OnPropertyChanged(nameof(StatisticsText));
        OnPropertyChanged(nameof(HasStatistics));

        Recount();

        IsLoading = false;
    }

    /// <summary>The whole repo in a phrase: how many mods, how many bytes they add up to, and how many versions are hidden.</summary>
    private static IReadOnlyList<string> DescribeRepo(IReadOnlyList<ModListItemViewModel> rows)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var mods = rows.Select(x => x.Mod.ModId).Distinct().Count();
        // Every row here is registered, and a registered version always has a size.
        var bytes = rows.Sum(x => x.Mod.SizeBytes.GetValueOrDefault());
        var hidden = rows.Count(x => x.IsHidden);

        return
        [
            Versions(rows.Count),
            mods == 1 ? "1 mod" : $"{mods:N0} mods",
            $"{ByteSize.Describe(bytes)} total",
            .. hidden > 0 ? [$"{hidden:N0} hidden"] : Array.Empty<string>()
        ];
    }

    private ModListItemViewModel CreateRow(CatalogModVersion version)
    {
        var item = _itemFactory.Create(_repo.Id, version);

        // A registered version has nothing to say about presence, and there is no draft to pick from:
        // the one status here is whether it is hidden.
        item.Status = version.IsHidden ? ModDisplayStatus.Hidden : ModDisplayStatus.None;
        item.IsSelectable = CanModify;
        item.IsPickable = CanPick(item);
        item.PickRestriction = CanModify && item.IsPickable is false ? "In use. Cannot be deleted." : null;
        item.ShowStatistics = true;
        item.Actions = _rowActions;

        // The row's own checkbox writes the flag without going through a gesture.
        item.PropertyChanged += OnRowPropertyChanged;

        return item;
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModListItemViewModel.IsSelected))
        {
            Selection.Recount();
        }
    }

    private bool Passes(ModListItemViewModel row)
        => row.Matches(_searchQuery)
            && (UnusedOnly is false || row.Mod.IsUnused)
            && (ShowHidden || row.IsHidden is false);

    private static string Describe(int visible, int total)
    {
        var noun = total == 1 ? "version" : "versions";

        return visible == total ? $"{total:N0} {noun}" : $"{visible:N0} of {total:N0} {noun}";
    }

    partial void OnSearchTextChanged(string value)
    {
        _searchQuery = ModSearchQuery.Parse(value, _catalog.Attributes);

        RefreshList();
    }

    partial void OnUnusedOnlyChanged(bool value)
        => RefreshList();

    partial void OnShowHiddenChanged(bool value)
        => RefreshList();

    private void RefreshList()
    {
        RepoView?.Refresh();

        Recount();
    }

    private void Recount()
    {
        RepoTotal = _registered.Count;
        RepoCount = _registered.Count(Passes);

        Selection.Recount();
    }


    public class Factory(IServiceProvider serviceProvider)
    {
        public RepoModsPageViewModel Create(Repo repo)
            => ActivatorUtilities.CreateInstance<RepoModsPageViewModel>(serviceProvider, repo);
    }
}
