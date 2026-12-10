using ModsDude.Client.Core.Connectivity;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Repos;
using ModsDude.Client.Core.Users;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Wpf.Account;
using ModsDude.Client.Wpf.Games;
using ModsDude.Client.Wpf.Home;
using ModsDude.Client.Wpf.Mods;
using ModsDude.Client.Wpf.Profiles;
using ModsDude.Client.Wpf.Repos.Archive;
using ModsDude.Client.Wpf.Repos;
using ModsDude.Client.Wpf.Settings;
using ModsDude.Client.Wpf.Storage;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Sidebar;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;

namespace ModsDude.Client.Wpf.Shell;
public partial class MainPageViewModel
    : PageViewModel, IDisposable
{
    private readonly IRepoStore _repoStore;
    private readonly RepoPageViewModel.Factory _repoPageViewModelFactory;
    private readonly GamePageViewModel.Factory _gamePageViewModelFactory;
    private readonly IShellNavigationService _shellNavigationService;
    private readonly ObservableCollectionSynchronizer<Repo, MenuItemViewModel, string> _reposSynchronizer;

    /// <summary>Where the app opens, and where it goes when the open page leaves the rail.</summary>
    private readonly MenuItemViewModel _homeMenuItem;

    /// <summary>Joining or creating a repo: the first of <see cref="PlaceItems"/>.</summary>
    private readonly MenuItemViewModel _joinOrCreateMenuItem;
    private readonly MenuItemViewModel _settingsMenuItem;
    private readonly StoragePageViewModel.Factory _storagePageViewModelFactory;

    private readonly ICurrentUserStore _currentUser;
    private readonly IProfileSyncStatusService _syncStatus;
    private readonly IConnectionRetry _connection;
    private readonly IModMetadataBackfillRunner _metadataBackfill;
    private readonly CancellationTokenSource _disposed = new();

    private bool _selectionRestored;


    public MainPageViewModel(
        IRepoStore repoStore,
        IFactory<HomePageViewModel> homePageViewModelFactory,
        RepoPageViewModel.Factory repoPageViewModelFactory,
        GamePageViewModel.Factory gamePageViewModelFactory,
        IFactory<JoinOrCreatePageViewModel> joinOrCreatePageViewModelFactory,
        IFactory<SettingsPageViewModel> settingsPageViewModelFactory,
        StoragePageViewModel.Factory storagePageViewModelFactory,
        IFactory<AccountPageViewModel> accountPageViewModelFactory,
        NavigationManager navigationManager,
        IShellNavigationService shellNavigationService,
        AccountViewModel account,
        ICurrentUserStore currentUser,
        IFactory<ArchivePageViewModel> archivePageViewModelFactory,
        IProfileSyncStatusService syncStatus,
        IConnectionRetry connection,
        IModMetadataBackfillRunner metadataBackfill)
    {
        _currentUser = currentUser;
        _syncStatus = syncStatus;
        _connection = connection;
        _metadataBackfill = metadataBackfill;

        _homeMenuItem = new MenuItemViewModel("Home", homePageViewModelFactory.Create)
            .WithIcon(MenuIcons.Home);

        HomeItems = [_homeMenuItem];

        _joinOrCreateMenuItem = new MenuItemViewModel("Join or create", joinOrCreatePageViewModelFactory.Create)
            .WithIcon(MenuIcons.JoinOrCreate);

        // Everything the rail leads to that is not a repo, straight after the last one.
        PlaceItems = [
            _joinOrCreateMenuItem,
            // A repo archived by any admin leaves every member's rail, so this is where somebody looks
            // when one they were using is suddenly not there.
            new MenuItemViewModel("Archive", archivePageViewModelFactory.Create).WithIcon(MenuIcons.Archive)
        ];

        _settingsMenuItem = new MenuItemViewModel("Settings", settingsPageViewModelFactory.Create).WithIcon(MenuIcons.Settings);
        _storagePageViewModelFactory = storagePageViewModelFactory;

        // About who is using the app rather than places in it, so at the foot of the rail.
        AccountItems = [
            _settingsMenuItem,
            new AccountItemViewModel(account, accountPageViewModelFactory.Create)
        ];

        Repos = [];

        // Nothing until the repo list is in: Home draws from it, and showing it before then would show
        // an empty app.
        NavManager = navigationManager;

        _repoStore = repoStore;
        _repoPageViewModelFactory = repoPageViewModelFactory;
        _gamePageViewModelFactory = gamePageViewModelFactory;
        _shellNavigationService = shellNavigationService;
        _reposSynchronizer = new(_repoStore.Repos, Repos, MapRepoToVm, x => x.Title, NaturalOrder.Comparer);

        // Two repos reading the same is a property of this list, and this list changes while the
        // user is looking at it - joining one, archiving one, or renaming one can make a pair
        // collide or stop colliding. So it is answered again on both, rather than once at build.
        Repos.CollectionChanged += OnReposChanged;
        ApplyTags();

        // One heading per game, because the rail's repos are only interchangeable within one. A game
        // installation belongs to a game, so two repos of one adapter configured for different games
        // offer disjoint game lists and nothing that works in one works in the other.
        ReposView = CollectionViewSource.GetDefaultView(Repos);
        ReposView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RepoItemViewModel.Game)));

        repoStore.RepoCreated += OnRepoCreated;
        NavManager.PropertyChanged += OnNavigationChanged;
        _syncStatus.Changed += OnSyncStatusChanged;

        _shellNavigationService.Register(this);
    }


    public NavigationManager NavManager { get; }

    public ObservableCollection<MenuItemViewModel> Repos { get; }

    /// <summary>
    /// The repo list as the rail draws it: the same entries, under one heading per game.
    /// </summary>
    /// <remarks>
    /// <b>Grouping only, no sorting of its own.</b> The order inside a group is the synchronizer's -
    /// naturally sorted by name, and kept that way through renames by moving the entry rather than
    /// rebuilding the list - and adding sort descriptions here would take that ordering over and then
    /// fail to notice a rename, which is the one thing the synchronizer exists to handle. Groups come
    /// out in the order their first repo does, which is stable for as long as the list is.
    /// </remarks>
    /// <summary>Home, above the repos.</summary>
    public IReadOnlyList<MenuItemViewModel> HomeItems { get; }

    public ICollectionView ReposView { get; }

    /// <summary>Join or create, and the archive of repos.</summary>
    public IReadOnlyList<MenuItemViewModel> PlaceItems { get; }

    /// <summary>Settings and the account page.</summary>
    public IReadOnlyList<MenuItemViewModel> AccountItems { get; }


    protected override void Init()
    {
        LoadAtStart();
    }

    public void Dispose()
    {
        // Stops the first load retrying for a shell nobody is looking at any more.
        _disposed.Cancel();

        _shellNavigationService.Unregister(this);

        _repoStore.RepoCreated -= OnRepoCreated;
        NavManager.PropertyChanged -= OnNavigationChanged;
        _syncStatus.Changed -= OnSyncStatusChanged;
        Repos.CollectionChanged -= OnReposChanged;

        foreach (var entry in Repos.OfType<RepoItemViewModel>())
        {
            entry.PropertyChanged -= OnRepoEntryChanged;
        }

        _reposSynchronizer.Dispose();
        NavManager.Dispose();
    }

    /// <summary>
    /// Selects a repo and hands back the page it opened, for a deep link from outside the rail.
    /// </summary>
    /// <returns>
    /// Null where the repo is not one of this account's, or where the page in front of the user
    /// refused to be navigated away from.
    /// </returns>
    public async Task<RepoPageViewModel?> TrySelectRepoAsync(Guid repoId)
    {
        if (FindRepo(repoId) is null)
        {
            await _repoStore.RefreshRepos(_disposed.Token);
        }

        if (FindRepo(repoId) is not RepoItemViewModel entry)
        {
            return null;
        }

        if (ReferenceEquals(NavManager.Current, entry) is false)
        {
            NavManager.Selected = entry;
        }

        return NavManager.CurrentPage as RepoPageViewModel;
    }

    public void SelectJoinOrCreate() => NavManager.Selected = _joinOrCreateMenuItem;

    /// <summary>Opens the storage page as a sub-page of Settings, which links to it. Back returns there.</summary>
    public void SelectStorage()
    {
        NavManager.Selected = new MenuItemViewModel("Storage", () => _storagePageViewModelFactory.Create(NavManager.GoBackCommand))
            .Under(_settingsMenuItem);
    }

    /// <summary>
    /// Opens a game's page as a sub-page of Home, which is where every game on this machine is
    /// listed. Back returns there.
    /// </summary>
    public void SelectGame(GameIdentity game)
    {
        NavManager.Selected = new MenuItemViewModel("Game", () => _gamePageViewModelFactory.Create(game, null, NavManager.GoBackCommand))
            .Under(_homeMenuItem);
    }


    /// <summary>
    /// The first load of the signed-in user and their repos, retried until the server answers - see
    /// <see cref="ConnectionRetry"/>.
    /// </summary>
    /// <remarks>
    /// Async void so that a failure waiting will not fix still reaches the error modal on the UI thread.
    /// </remarks>
    private async void LoadAtStart()
    {
        // Each part skipped where it is already in: a deep link may have got the list while this was waiting.
        var attempt = async (CancellationToken cancellationToken) =>
        {
            await _currentUser.GetAsync(cancellationToken);

            if (_repoStore.HasLoaded is false)
            {
                await _repoStore.RefreshRepos(cancellationToken);
            }

            SelectLandingPage();
        };

        await _connection.RunAsync(ConnectionTarget.Server, attempt, _disposed.Token);

        // Once per signed-in shell: the repo list is what it plans from.
        _metadataBackfill.Request();
    }

    /// <summary>
    /// Where the app opens: Home.
    /// </summary>
    /// <remarks>
    /// Only once. Jumping the user back to Home because the list was read again would be its own bug.
    /// Nor where something was chosen while the list was still on its way.
    /// </remarks>
    private void SelectLandingPage()
    {
        if (_selectionRestored)
        {
            return;
        }

        _selectionRestored = true;

        if (NavManager.Selected is null)
        {
            NavManager.Selected = _homeMenuItem;
        }
    }

    /// <summary>
    /// Opens Home where the page has gone blank - which is the open repo leaving the list, archived or
    /// left, and the repo list letting go of it as its row went.
    /// </summary>
    /// <remarks>
    /// Looked at once the dispatcher is idle rather than at once, because every navigation passes through
    /// nothing on its way to the next page, and only a nothing still there afterwards is a blank page.
    /// </remarks>
    private void FallBackToHome()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed.IsCancellationRequested is false && NavManager.Selected is null && NavManager.CurrentPage is null)
            {
                NavManager.Selected = _homeMenuItem;
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    private void OnNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NavigationManager.CurrentPage) && NavManager.CurrentPage is null && _selectionRestored)
        {
            FallBackToHome();
        }
    }

    /// <summary>
    /// Re-asks every repo entry whether the profile its game follows has drifted, because that can
    /// change while nothing about the list does.
    /// </summary>
    private void OnSyncStatusChanged(object? sender, EventArgs e)
    {
        foreach (var entry in Repos.OfType<RepoItemViewModel>())
        {
            entry.RefreshSyncState(_syncStatus);
        }
    }

    private void OnRepoCreated(Guid repoId)
    {
        if (Repos.OfType<RepoItemViewModel>().FirstOrDefault(x => x.Id == repoId) is RepoItemViewModel repo)
        {
            NavManager.Selected = repo;
        }
    }


    private void OnReposChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // The synchronizer inserts and removes one entry at a time, and a rename arrives as a Move,
        // so every action here is one where the set of names may have changed.
        foreach (var entry in e.OldItems?.OfType<RepoItemViewModel>() ?? [])
        {
            entry.PropertyChanged -= OnRepoEntryChanged;
        }

        foreach (var entry in e.NewItems?.OfType<RepoItemViewModel>() ?? [])
        {
            entry.PropertyChanged -= OnRepoEntryChanged;
            entry.PropertyChanged += OnRepoEntryChanged;
        }

        ApplyTags();
    }

    /// <summary>
    /// A renamed repo republishes its title, which is the only thing that can make two entries read
    /// the same without the list itself changing.
    /// </summary>
    private void OnRepoEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MenuItemViewModel.Title))
        {
            ApplyTags();
        }
    }

    /// <summary>
    /// Puts a tag on every repo that shares its name with another one here, and takes it off every
    /// repo that does not. Setting <c>Tag</c> does not republish <c>Title</c>, so this cannot feed
    /// itself through <see cref="OnRepoEntryChanged"/>.
    /// </summary>
    private void ApplyTags()
    {
        var entries = Repos.OfType<RepoItemViewModel>().ToList();
        var ambiguous = RepoDisplay.FindAmbiguous(entries.Select(x => (x.Id, x.Name)));

        foreach (var entry in entries)
        {
            entry.ShowTagIf(ambiguous.Contains(entry.Id));
        }
    }

    private RepoItemViewModel? FindRepo(Guid repoId)
        => Repos.OfType<RepoItemViewModel>().FirstOrDefault(x => x.Id == repoId);

    private RepoItemViewModel MapRepoToVm(Repo repo)
    {
        var entry = new RepoItemViewModel(repo, _repoPageViewModelFactory);
        entry.RefreshSyncState(_syncStatus);

        return entry;
    }
}
