using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Wpf.Mods;
using ModsDude.Client.Wpf.Shared.Behaviors;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Sidebar;
using ModsDude.Client.Wpf.Shell.Toasts;
using System.Collections.ObjectModel;

namespace ModsDude.Client.Wpf.Profiles;

/// <summary>Where a link into a profile's history arrives.</summary>
/// <param name="Revision">The revision to select, or null for the latest.</param>
/// <param name="CompareWith">Shows the selected revision's changes compared with this revision. Null shows its contents.</param>
public sealed record HistoryArrival(int? Revision, int? CompareWith);


/// <summary>
/// A profile's history: every revision on the left, what the selected one pinned on the right.
/// </summary>
/// <remarks>
/// <para>
/// Master and detail on one page rather than a list that navigates somewhere. Comparing "what did
/// it hold then" against "what does it hold now" is the whole reason to open a history, and a page
/// you have to leave to answer that makes it two acts of memory instead of one.
/// </para>
/// <para>
/// <b>Readable at Guest, actionable at Member.</b> Somebody who syncs this profile without curating
/// it is exactly the person who wants to know what changed under them - and, when a save breaks
/// their game, which revision to ask an editor to put back.
/// </para>
/// <para>
/// <b>Restoring copies forward.</b> It never deletes the revisions in between: what is on the
/// server stays on the server, which is what makes both this and an accidental overwrite
/// recoverable.
/// </para>
/// </remarks>
public partial class ProfileHistoryPageViewModel : PageViewModel, IDisposable
{
    private readonly Repo _repo;
    private readonly Profile _profile;
    private readonly IProfileService _profileService;
    private readonly IProfileStore _profileStore;
    private readonly ModListItemViewModel.Factory _itemFactory;
    private readonly IModalService _modalService;
    private readonly IErrorReporter _errorReporter;
    private readonly TimeProvider _time;
    private readonly LatestLoad _modsLoad;
    private readonly LatestLoad _changesLoad;
    private readonly IToastService _toasts;
    private readonly IShellNavigationService _shellNavigation;
    // Keyed on the revision alone: after a lost answer the head shown may be the restore's own.
    private readonly RequestIdKeeper<int> _restoreRequestIds = new();

    /// <summary>Stops the page's reads when it is closed. What it writes is one short request each, and finishes.</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>The revision the next reload selects, set by whoever asked for it.</summary>
    private int? _selectOnReload;

    /// <summary>The head of the history on screen, which is what a restore is based on.</summary>
    private int _shownHead;

    /// <summary>
    /// Where a deep link asked to arrive, used once and then forgotten - a later refresh keeps
    /// whatever the user has since selected rather than jumping back to where they arrived.
    /// </summary>
    private HistoryArrival? _arrival;


    /// <summary>
    /// Arrives where a link asked: applied now when the history is on screen, or when it next is.
    /// </summary>
    /// <remarks>
    /// A method rather than a constructor parameter: <c>ActivatorUtilities</c> matches the arguments
    /// it is handed by type, and a value that is sometimes absent is exactly the shape it cannot
    /// match. The factory calls it before the page initializes.
    /// </remarks>
    public void Arrive(HistoryArrival arrival)
    {
        _arrival = arrival;

        if (IsLoading is false)
        {
            if (History.Window is ProfileHistory history && ReachesArrival(history))
            {
                ApplyArrival();
            }
            else
            {
                _ = ReloadAsync(Selected?.Number);
            }
        }
    }


    public ProfileHistoryPageViewModel(
        Repo repo,
        Profile profile,
        IProfileService profileService,
        IProfileStore profileStore,
        ModListItemViewModel.Factory itemFactory,
        IModalService modalService,
        IErrorReporter errorReporter,
        IToastService toasts,
        IShellNavigationService shellNavigation,
        TimeProvider time,
        ILogger<ProfileHistoryPageViewModel> logger)
    {
        _errorReporter = errorReporter;
        _time = time;
        _modsLoad = new LatestLoad(loading => IsLoadingMods = loading, logger, _lifetime.Token);
        _changesLoad = new LatestLoad(loading => IsLoadingChanges = loading, logger, _lifetime.Token);
        _toasts = toasts;
        _shellNavigation = shellNavigation;
        _repo = repo;
        _profile = profile;
        _profileService = profileService;
        _profileStore = profileStore;
        _itemFactory = itemFactory;
        _modalService = modalService;

        CanEdit = repo.MembershipLevel >= RepoMembershipLevel.Member;

        // Admin, not Member. Keeping history is what makes an old revision reproducible, so throwing
        // it away is not part of running a repo - it is reclaiming space, which belongs to whoever
        // is responsible for the repo rather than to whoever is editing a profile today.
        CanPrune = repo.MembershipLevel >= RepoMembershipLevel.Admin;

        History = new OlderPages<ProfileHistory>(
            loading => IsLoading = loading,
            history => history.HasOlder,
            Publish,
            AppendOlder,
            exception => _errorReporter.ShowAsync(exception, $"reading the history of '{_profile.Name}'"),
            logger,
            _lifetime.Token);

        Revisions = [];
        Mods = [];
        Changes = [];
        ComparisonTargets = [];

        // The profile editor's selection, over a list with no search: what is shown is everything.
        // Enter and a double click have nothing to do here beyond the pick they already made.
        Selection = new ModListSelection(
            shown: () => Revisions,
            all: () => Revisions,
            activate: _ => { },
            verb: "Delete",
            describe: DescribeDelete);

        Selection.Changed += OnSelectionChanged;
    }


    public string ProfileName => _profile.Name;

    /// <summary>Whether restoring and branching are on offer at all. Reading a history is not.</summary>
    public bool CanEdit { get; }

    public ObservableCollection<ProfileRevisionViewModel> Revisions { get; }

    /// <summary>The revisions read so far, and Load older for the rest.</summary>
    public OlderPages<ProfileHistory> History { get; }

    /// <summary>
    /// The picked revisions. One pick is a revision to read, which is what <see cref="Selected"/>
    /// follows; several are a set to delete, and the right-hand pane says what deleting it would do.
    /// </summary>
    public ModListSelection Selection { get; }

    /// <summary>What the selected revision pinned.</summary>
    public ObservableCollection<PinnedModViewModel> Mods { get; }

    /// <summary>What changed between the selected revision and the one it is compared with.</summary>
    public ObservableCollection<ProfileModChangeViewModel> Changes { get; }

    /// <summary>
    /// The revisions the selected one can be compared with - every other one, newest first.
    /// </summary>
    public ObservableCollection<ProfileRevisionViewModel> ComparisonTargets { get; }

    /// <summary>
    /// The revision the right-hand pane shows: the picked one while exactly one is picked, and none
    /// otherwise. Set from <see cref="Selection"/> rather than bound to the list, so that the pane
    /// and the highlight can never disagree about which revision is meant.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(SelectedTitle))]
    [NotifyPropertyChangedFor(nameof(CanRestoreSelected))]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAsCommand))]
    private ProfileRevisionViewModel? _selected;

    /// <summary>
    /// Which question the right-hand pane is answering: what this revision held, or what it did.
    /// </summary>
    /// <remarks>
    /// Two views of one pane rather than two pages. "What did it hold" and "what changed" are asked
    /// about the same revision, seconds apart, and a comparison you have to navigate away to see
    /// makes it two acts of memory instead of one.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowContents))]
    private bool _showChanges;

    /// <summary>
    /// What the selected revision is compared with. Defaults to the revision before it, so the
    /// summary on its own row and this pane are describing the same thing.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComparisonTitle))]
    private ProfileRevisionViewModel? _comparedWith;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsNothing))]
    private bool _isLoading = true;

    [ObservableProperty]
    private bool _isLoadingMods;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoChanges))]
    private bool _isLoadingChanges;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoChanges))]
    private bool _comparisonIsEmpty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAsCommand))]
    [NotifyCanExecuteChangedFor(nameof(PruneCommand))]
    private bool _isWorking;


    public bool HasSelection => Selected is not null;

    public bool ShowContents => ShowChanges is false;

    public bool HasNoChanges => ComparisonIsEmpty && IsLoadingChanges is false;

    public string ComparisonTitle => ComparedWith is null
        ? "Nothing to compare with"
        : $"Compared with revision {ComparedWith.Number}";

    /// <summary>
    /// Two revisions can genuinely hold the same list - comparing a restore with what it restored is
    /// the ordinary way that happens - so this says which, rather than reading as a failure.
    /// </summary>
    public string NoChangesText => (Selected, ComparedWith) switch
    {
        (not null, null) => "Nothing to compare with",
        (not null, not null) => "No changes",
        _ => ""
    };

    public string SelectedTitle => Selected is null
        ? ""
        : Selected.IsHead
            ? $"Revision {Selected.Number} · the current list"
            : $"Revision {Selected.Number}";

    /// <summary>
    /// Restoring the revision that is already current would record a restore that changes nothing.
    /// The server would accept it; offering it is what would be silly.
    /// </summary>
    public bool CanRestoreSelected => Selected is not null && Selected.IsHead is false;


    /// <summary>
    /// Whether pruning is on offer at all. Admin only - see the constructor.
    /// </summary>
    public bool CanPrune { get; }

    /// <summary>The pane's own state while several revisions are picked.</summary>
    public bool ShowsSeveral => Selection.SelectedCount > 1;

    /// <summary>The pane's own state while nothing is picked, once there is something to pick.</summary>
    public bool ShowsNothing => Selection.SelectedCount == 0 && IsLoading is false;

    public string SeveralTitle => $"{Selection.SelectedCount} revisions selected";

    public bool ShowsSelectionBar => CanPrune && Selection.HasSelection;

    public bool ShowsRevisionActions => CanEdit && HasSelection;

    /// <summary>
    /// What deleting the picked set would actually do, for an admin - or, for anybody else, how to
    /// get back to reading one.
    /// </summary>
    public string SeveralText => CanPrune
        ? DeletableCount switch
        {
            0 => "None can be deleted",
            1 => "1 can be deleted",
            var count when count == Selection.SelectedCount => $"All {count} can be deleted",
            var count => $"{count} can be deleted"
        }
        : "Select one revision to see its mods";

    /// <summary>
    /// Which of the picked revisions a delete would leave, and why - so the count on the button is
    /// never a surprise. Null where it would delete every one of them.
    /// </summary>
    public string? KeptText
    {
        get
        {
            var picked = Picked();
            var head = picked.Any(x => x.IsHead);
            var played = picked.Count(x => x.IsHead is false && x.IsPlayedOn);

            var parts = new List<string>();

            if (head)
            {
                parts.Add(picked.Count == 1 ? "The current revision cannot be deleted." : "The current revision is kept.");
            }

            if (played > 0)
            {
                parts.Add(picked.Count == 1
                    ? "A savegame snapshot was played on it. It is kept."
                    : played == 1
                        ? "1 was played on a savegame snapshot and is kept."
                        : $"{played} were played on savegame snapshots and are kept.");
            }

            return parts.Count == 0 ? null : string.Join(" ", parts);
        }
    }

    public bool HasKept => KeptText is not null;

    private int DeletableCount => Picked().Count(x => x.CanPrune);


    /// <summary>
    /// Deletes the picked revisions that can go, and says what it could not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the picked rows that pass <see cref="ProfileRevisionViewModel.CanPrune"/> are sent. The
    /// rest are part of the selection because a click has to highlight what it lands on, not because
    /// anybody asked for them to go - and the bar has already said they stay.
    /// </para>
    /// <para>
    /// One request for the whole selection: the server deletes what it can and names what it cannot,
    /// so a hundred revisions blocked by one savegame comes back as an answer rather than as a
    /// hundred separate refusals to reassemble.
    /// </para>
    /// <para>
    /// The confirmation says what is lost, because nothing else will. A pruned revision is not
    /// recoverable and the mod list it held stops being reproducible - which is the whole reason
    /// history is kept, and therefore the whole reason this is a deliberate act rather than a
    /// retention policy running in the background.
    /// </para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanPruneNow))]
    private async Task Prune()
    {
        var rows = Picked().Where(x => x.CanPrune).OrderByDescending(x => x.Number).ToList();
        var marked = rows.Select(x => x.Number).ToList();

        if (marked.Count == 0)
        {
            return;
        }

        var confirmation = new ConfirmLossModalViewModel(
            marked.Count == 1 ? "Delete this revision?" : $"Delete {marked.Count} revisions?",
            "Their mod lists cannot be brought back. Mod versions only they use can then be deleted from the repo.",
            [.. rows.Select(x => x.Title)],
            "Delete",
            "Cancel");

        await _modalService.Show(confirmation);

        if (confirmation.Choice is not ConfirmLossChoice.Confirm)
        {
            return;
        }

        IsWorking = true;

        try
        {
            var result = await _profileService.PruneRevisions(_repo.Id, _profile.Id, marked, CancellationToken.None);

            _toasts.Show(Describe(result));

            if (result.Blocked.Any())
            {
                await _modalService.Show(new BlockedRevisionsModalViewModel(
                    _profile.Name, result, GoToSavegameAsync));
            }

            await ReloadAsync(null);
        }
        catch (Exception exception)
        {
            await _errorReporter.ShowAsync(exception, "pruning a profile's revisions");
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    private void SelectAll() => Selection.SelectAllShown();

    [RelayCommand]
    private void ClearSelection() => Selection.ClearSelection();

    /// <summary>
    /// Picks every revision that can be deleted and nothing else - the header's box picks every row,
    /// the current one included, which is the list's gesture rather than the pruning one.
    /// </summary>
    [RelayCommand]
    private void SelectDeletable()
    {
        Selection.ClearSelection();

        foreach (var revision in Revisions.Where(x => x.CanPrune))
        {
            revision.IsSelected = true;
        }

        Selection.Recount();
    }


    private bool CanPruneNow() => CanPrune && IsWorking is false && DeletableCount > 0;

    private List<ProfileRevisionViewModel> Picked() => [.. Selection.Picked().OfType<ProfileRevisionViewModel>()];

    private string DescribeDelete(IReadOnlyList<ISelectableRow> picked)
    {
        var count = picked.OfType<ProfileRevisionViewModel>().Count(x => x.CanPrune);

        return count switch
        {
            0 => "Nothing to delete",
            1 => "Delete 1 revision",
            _ => $"Delete {count} revisions"
        };
    }

    /// <summary>
    /// A row's own checkbox moves its flag without a gesture, so the counts are redone here. A
    /// gesture's own writes land here too, and the selection ignores those until it recounts once.
    /// </summary>
    private void OnRevisionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileRevisionViewModel.IsSelected))
        {
            Selection.Recount();
        }
    }

    private void OnSelectionChanged()
    {
        var picked = Picked();

        Selected = picked.Count == 1 ? picked[0] : null;

        OnPropertyChanged(nameof(ShowsSeveral));
        OnPropertyChanged(nameof(ShowsNothing));
        OnPropertyChanged(nameof(SeveralTitle));
        OnPropertyChanged(nameof(SeveralText));
        OnPropertyChanged(nameof(ShowsSelectionBar));
        OnPropertyChanged(nameof(ShowsRevisionActions));
        OnPropertyChanged(nameof(KeptText));
        OnPropertyChanged(nameof(HasKept));

        PruneCommand.NotifyCanExecuteChanged();
    }

    private Task<bool> GoToSavegameAsync(Guid savegameId)
        => _shellNavigation.GoToAsync(_repo.Id, new RepoDestination.Savegame(savegameId));

    private static string Describe(PruneProfileRevisionsResponse result)
    {
        var blocked = result.Blocked.Count();

        var deleted = result.Deleted == 1 ? "1 revision deleted" : $"{result.Deleted} revisions deleted";

        return blocked == 0
            ? deleted
            : $"{deleted} · {(blocked == 1 ? "1 kept" : $"{blocked} kept")}";
    }

    protected override void Init()
    {
        // Closed before it was first shown: nothing is left to show it on.
        if (_lifetime.IsCancellationRequested)
        {
            return;
        }

        _ = ReloadAsync(null);

        // Retention and other people's saves change the history without a word to this page; the
        // profiles being read again is when it may have.
        _profileStore.Reread += OnProfilesReread;
    }


    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task Restore()
    {
        if (Selected is not ProfileRevisionViewModel revision)
        {
            return;
        }

        var confirmation = new ConfirmationModalViewModel(
            $"Restore revision {revision.Number}?",
            "Saved as a new revision. The current mods stay in the history.",
            IconKind.Question,
            "Restore",
            "Cancel");

        await _modalService.Show(confirmation);

        if (confirmation.Result is false)
        {
            return;
        }

        IsWorking = true;

        try
        {
            var restored = await _profileStore.RestoreRevisionAsync(
                _profile, _restoreRequestIds.For(revision.Number), revision.Number, _shownHead, CancellationToken.None);

            _restoreRequestIds.Forget();

            _toasts.Show($"Restored revision {revision.Number} as revision {restored.Number}. Apply the profile to use it.");

            await ReloadAsync(select: restored.Number);
        }
        catch (UserFriendlyException exception)
        {
            // The newer revision is what the refusal is about, so it is put on screen before saying so.
            await ReloadAsync(select: null);
            await _errorReporter.ShowAsync(exception, $"restoring revision {revision.Number} of '{_profile.Name}'");
        }
        finally
        {
            IsWorking = false;
        }
    }

    private bool CanRestore() => CanEdit && IsWorking is false && CanRestoreSelected;

    /// <summary>
    /// Branches the selected revision off into a profile of its own. The same primitive as a
    /// restore, pointed somewhere else - which is why an old revision being read-only costs nobody
    /// anything: taking it somewhere it can be edited is one modal away.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSaveAs))]
    private async Task SaveAs()
    {
        if (Selected is not ProfileRevisionViewModel revision)
        {
            return;
        }

        // One per name asked for in this modal, so a retry after a lost answer finds the profile it made.
        var requestIds = new RequestIdKeeper<string>();

        IsWorking = true;

        try
        {
            var name = await NameModalViewModel.AskAsync(
                _modalService,
                "Name the new profile",
                $"Starts as a copy of revision {revision.Number}.",
                $"{_profile.Name} (revision {revision.Number})",
                "Create",
                async name =>
                {
                    try
                    {
                        await _profileStore.CreateAsync(
                            _repo.Id,
                            requestIds.For(name),
                            name,
                            new CopyProfileRevisionRequest { ProfileId = _profile.Id, Revision = revision.Number },
                            CancellationToken.None);

                        return null;
                    }
                    catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.NameTaken)
                    {
                        return "That name is taken.";
                    }
                });

            if (name is not null)
            {
                _toasts.Show($"Created '{name}'");
            }
        }
        finally
        {
            IsWorking = false;
        }
    }

    private bool CanSaveAs() => CanEdit && IsWorking is false && HasSelection;

    [RelayCommand]
    private Task Refresh() => ReloadAsync(Selected?.Number);

    /// <summary>
    /// The pane switch, as commands rather than a two-way bound flag: a radio button binding
    /// <c>IsChecked</c> two-way fires on the way out as well as the way in, so both halves of the
    /// pair would set the property and the second one would undo the first.
    /// </summary>
    [RelayCommand]
    private void ShowContentsView() => ShowChanges = false;

    [RelayCommand]
    private void ShowChangesView() => ShowChanges = true;


    partial void OnSelectedChanged(ProfileRevisionViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        RefreshComparisonTargets(value);

        _ = LoadModsAsync(value.Number);
    }

    partial void OnComparedWithChanged(ProfileRevisionViewModel? value)
    {
        _ = LoadChangesAsync();
    }

    partial void OnShowChangesChanged(bool value)
    {
        // Not loaded until it is looked at: a comparison is two more reads, and most visits to a
        // history only ever ask what a revision held.
        if (value)
        {
            _ = LoadChangesAsync();
        }
    }

    /// <summary>
    /// Every other revision, and by default the one immediately before the selected one - which is
    /// what the selected row's own summary counts describe, so the two agree until somebody asks a
    /// different question.
    /// </summary>
    private void RefreshComparisonTargets(ProfileRevisionViewModel selected)
    {
        ComparisonTargets.Clear();

        foreach (var revision in Revisions.Where(x => x.Number != selected.Number))
        {
            ComparisonTargets.Add(revision);
        }

        // Assigning this is what loads the comparison, so it is the last thing that happens here.
        ComparedWith = ComparisonTargets.FirstOrDefault(x => x.Number == selected.Number - 1)
            ?? ComparisonTargets.FirstOrDefault();
    }


    /// <summary>
    /// Reads the history again from the newest revision, down as far as was read before, and further
    /// where the revision to select or a link's revisions are older than that.
    /// </summary>
    private Task ReloadAsync(int? select)
    {
        _selectOnReload = select;

        var depth = History.Window?.Oldest;

        return History.ReloadAsync(
            token => _profileService.GetHistory(_repo.Id, _profile.Id, null, token),
            async (history, token) => history.Append(
                await _profileService.GetHistory(_repo.Id, _profile.Id, history.NextCursor, token)),
            history => (depth is int oldest && history.Reaches(oldest) is false)
                || (select is int wanted && history.Reaches(wanted) is false)
                || ReachesArrival(history) is false);
    }

    private bool ReachesArrival(ProfileHistory history)
        => (_arrival?.Revision is not int revision || history.Reaches(revision))
            && (_arrival?.CompareWith is not int other || history.Reaches(other));

    private void OnProfilesReread(Guid repoId)
    {
        if (repoId == _repo.Id)
        {
            _ = ReloadAsync(Selected?.Number);
        }
    }

    public void Dispose()
    {
        _profileStore.Reread -= OnProfilesReread;
        _lifetime.Cancel();
    }

    private void Publish(ProfileHistory history)
    {
        var wanted = _selectOnReload ?? _arrival?.Revision ?? Selected?.Number ?? history.HeadRevision;

        _selectOnReload = null;

        _shownHead = history.HeadRevision;

        foreach (var existing in Revisions)
        {
            existing.PropertyChanged -= OnRevisionChanged;
        }

        Revisions.Clear();

        AddRows(history, history.Revisions);

        // The rows are new, so nothing is picked - including after a prune, where the picks that are
        // gone were the whole point. Picking one is what loads its mod list, so it happens after the
        // rows exist rather than as part of building them.
        if ((Revisions.FirstOrDefault(x => x.Number == wanted) ?? Revisions.FirstOrDefault()) is { } arrival)
        {
            Selection.Click(arrival);
        }
        else
        {
            Selection.Recount();
        }

        ApplyArrival();
    }

    /// <summary>
    /// Adds the rows of an older page below the ones shown, leaving the selection, the picks and the
    /// comparison as they are.
    /// </summary>
    private void AppendOlder(ProfileHistory history)
    {
        var added = AddRows(history, history.Revisions.Skip(Revisions.Count));

        if (Selected is not null)
        {
            foreach (var row in added)
            {
                ComparisonTargets.Add(row);
            }
        }

        Selection.Recount();
    }

    private List<ProfileRevisionViewModel> AddRows(ProfileHistory history, IEnumerable<ProfileRevisionDto> revisions)
    {
        var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
        var added = new List<ProfileRevisionViewModel>();

        foreach (var revision in revisions)
        {
            var row = new ProfileRevisionViewModel(revision, revision.Number == history.HeadRevision, today);

            // A row's checkbox writes its flag without going through the selection.
            row.PropertyChanged += OnRevisionChanged;

            Revisions.Add(row);
            added.Add(row);
        }

        return added;
    }

    /// <summary>
    /// Selects the revision a link asked for and, where it asked for a comparison, shows the changes
    /// against that revision. The reload before it reads far enough to hold both. A revision that has
    /// been pruned is left out: the selection then stays on what is shown and the comparison on its default.
    /// </summary>
    private void ApplyArrival()
    {
        if (_arrival is not HistoryArrival arrival)
        {
            return;
        }

        _arrival = null;

        if (arrival.Revision is int number
            && Revisions.FirstOrDefault(x => x.Number == number) is { } row
            && ReferenceEquals(row, Selected) is false)
        {
            Selection.Click(row);
        }

        if (arrival.CompareWith is int other)
        {
            if (ComparisonTargets.FirstOrDefault(x => x.Number == other) is { } against)
            {
                ComparedWith = against;
            }

            ShowChanges = true;
        }
    }

    /// <summary>
    /// Reads one revision's mod list. Deliberately not cached: a history is walked a few rows at a
    /// time, and holding every revision's two thousand mods to save a request nobody made twice is
    /// the wrong trade.
    /// </summary>
    private Task LoadModsAsync(int revision)
        => _modsLoad.RunAsync(
            token => _profileService.GetPinnedMods(_repo.Id, _profile.Id, revision, token),
            pinned =>
            {
                Mods.Clear();

                foreach (var mod in pinned)
                {
                    Mods.Add(new PinnedModViewModel(mod, _repo.Id, _itemFactory));
                }
            },
            exception =>
            {
                Mods.Clear();

                return _errorReporter.ShowAsync(exception, $"reading revision {revision} of '{_profile.Name}'");
            });

    /// <summary>
    /// Compares the selected revision with the chosen one. Skipped entirely while the Contents view
    /// is showing, so picking through a history costs one read a row rather than three.
    /// </summary>
    private Task LoadChangesAsync()
    {
        if (ShowChanges is false)
        {
            return Task.CompletedTask;
        }

        if (Selected is not ProfileRevisionViewModel selected || ComparedWith is not ProfileRevisionViewModel against)
        {
            _changesLoad.Cancel();
            Changes.Clear();
            ComparisonIsEmpty = true;

            return Task.CompletedTask;
        }

        return _changesLoad.RunAsync(
            token => _profileService.CompareRevisions(_repo.Id, _profile.Id, against.Number, selected.Number, token),
            comparison =>
            {
                Changes.Clear();

                foreach (var change in comparison.Changes)
                {
                    Changes.Add(new ProfileModChangeViewModel(change, _repo.Id, _itemFactory));
                }

                ComparisonIsEmpty = comparison.IsEmpty;
            },
            exception =>
            {
                Changes.Clear();
                ComparisonIsEmpty = true;

                return _errorReporter.ShowAsync(
                    exception,
                    $"comparing revisions {against.Number} and {selected.Number} of '{_profile.Name}'");
            });
    }


    public class Factory(IServiceProvider serviceProvider)
    {
        public ProfileHistoryPageViewModel Create(Repo repo, Profile profile, HistoryArrival? arrival)
        {
            var page = ActivatorUtilities.CreateInstance<ProfileHistoryPageViewModel>(serviceProvider, repo, profile);

            if (arrival is not null)
            {
                page.Arrive(arrival);
            }

            return page;
        }
    }
}
