using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Savegames;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Wpf.Shared;
using ModsDude.Client.Wpf.Shell.Modals;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Toasts;
using System.Collections.ObjectModel;

namespace ModsDude.Client.Wpf.Repos.Archive;

/// <summary>
/// What the repo has put away: its archived profiles and savegames, with the two things that can be
/// done to one.
/// </summary>
/// <remarks>
/// <para>
/// <b>Open to everybody, actionable by an admin.</b> A profile that quietly vanished from the
/// sidebar has to be explainable to whoever noticed, so the page is not gated - only Restore and
/// Delete are. Hiding the archive would turn "where did it go" into a question nobody but an admin
/// could answer.
/// </para>
/// <para>
/// <b>The archived-at timestamp is on every row, and it is load-bearing.</b> Archived things do not
/// hold their names, so several of them may be called the same thing; when they were put away is
/// the only thing telling them apart.
/// </para>
/// <para>
/// Profiles and savegames share one page because they share one question - what has this repo put
/// away - and two pages called Archive under one repo would be two places to look.
/// </para>
/// <para>
/// Both lists are the stores' and are shown again whenever either store changes, so the change poll
/// keeps the page current.
/// </para>
/// </remarks>
public partial class RepoArchivePageViewModel : PageViewModel, IDisposable
{
    private readonly Repo _repo;
    private readonly IProfileStore _profileStore;
    private readonly IGameRepository _games;
    private readonly ISavegamesClient _savegamesClient;
    private readonly ISavegameStore _savegames;
    private readonly IModalService _modalService;
    private readonly IErrorReporter _errorReporter;
    private readonly IToastService _toasts;

    private readonly CancellationTokenSource _lifetime = new();

    private Guid? _highlightOnce;


    public RepoArchivePageViewModel(
        Repo repo,
        IProfileStore profileStore,
        IGameRepository games,
        ISavegamesClient savegamesClient,
        ISavegameStore savegames,
        IModalService modalService,
        IErrorReporter errorReporter,
        IToastService toasts)
    {
        _repo = repo;
        _profileStore = profileStore;
        _games = games;
        _savegamesClient = savegamesClient;
        _savegames = savegames;
        _modalService = modalService;
        _errorReporter = errorReporter;
        _toasts = toasts;

        // Restoring is the same level as the archiving it undoes - curating the repo's profiles and
        // saves is what a Member is for. Losing one for good is not.
        CanRestore = repo.MembershipLevel >= RepoMembershipLevel.Member;
        CanDelete = repo.MembershipLevel >= RepoMembershipLevel.Admin;

        RepoName = repo.Name;

        _profileStore.Changed += OnStoreChanged;
        _savegames.Changed += OnStoreChanged;
    }


    /// <summary>
    /// Which row a link asked to be shown, used once and then forgotten.
    /// </summary>
    /// <remarks>
    /// A link into an archived savegame lands here rather than on the saves list, because an
    /// archived savegame has no row there - the archive row <em>is</em> the savegame, so picking it
    /// out is what "take them to it" means for one.
    /// </remarks>
    public void HighlightOnArrival(Guid? id) => _highlightOnce = id;

    public string RepoName { get; }

    /// <summary>Whether Restore is offered. Reading the archive is open to everybody.</summary>
    public bool CanRestore { get; }

    /// <summary>Whether permanent deletion is offered.</summary>
    public bool CanDelete { get; }

    public ObservableCollection<ArchivedItemViewModel> Profiles { get; } = [];
    public ObservableCollection<ArchivedItemViewModel> Savegames { get; } = [];

    [ObservableProperty]
    private bool _isLoading = true;

    [ObservableProperty]
    private bool _isWorking;

    public bool HasProfiles => Profiles.Count > 0;
    public bool HasSavegames => Savegames.Count > 0;

    public bool IsEmpty => IsLoading is false && HasProfiles is false && HasSavegames is false;


    /// <summary>Whether the repo's game has profiles, and so whether archived ones are read at all.</summary>
    private bool HasProfileSupport => _repo.Adapter.HasProfiles;

    /// <summary>
    /// The first load runs off the UI thread, so it only reads into the stores. The rows are filled in
    /// <see cref="OnInitCompleted"/>: both lists are bound, and a bound collection refuses to be
    /// changed from any thread but the dispatcher's.
    /// </summary>
    protected override async Task InitAsync()
    {
        if (HasProfileSupport)
        {
            await _profileStore.EnsureArchivedLoadedAsync(_repo.Id, _lifetime.Token);
        }

        await _savegames.EnsureArchivedLoadedAsync(_repo.Id, _lifetime.Token);
    }

    protected override void OnInitCompleted()
    {
        Publish();

        IsLoading = false;
        Notify();
    }

    public void Dispose()
    {
        _profileStore.Changed -= OnStoreChanged;
        _savegames.Changed -= OnStoreChanged;
        _lifetime.Cancel();
    }

    /// <summary>
    /// Reported here rather than rethrown, so the modal names what was being read - and so a page
    /// that failed to load stops claiming it is still loading.
    /// </summary>
    protected override void OnInitFailed(Exception exception)
    {
        IsLoading = false;
        Notify();

        if (exception is OperationCanceledException)
        {
            // Navigated away.
            return;
        }

        _ = _errorReporter.ShowAsync(exception, "reading the repo's archive");
    }

    [RelayCommand]
    private async Task Refresh() => await ReloadAsync();


    /// <summary>Raised on the stores' thread, which is the dispatcher.</summary>
    private void OnStoreChanged(Guid repoId)
    {
        if (repoId == _repo.Id)
        {
            Publish();
            Notify();
        }
    }

    /// <summary>Fills the two lists from the stores, most recently archived first. Dispatcher thread only.</summary>
    private void Publish()
    {
        Profiles.Clear();
        Savegames.Clear();

        var profiles = HasProfileSupport ? _profileStore.Archived(_repo.Id) : [];

        foreach (var profile in profiles.OrderByDescending(x => x.ArchivedAt).ThenBy(x => x.Name, StringComparer.CurrentCulture).ThenBy(x => x.Id))
        {
            Profiles.Add(new ArchivedItemViewModel(
                profile.Id, profile.Name, profile.ArchivedAt, CanRestore, CanDelete, RestoreProfileAsync, DeleteProfileAsync)
            {
                IsHighlighted = profile.Id == _highlightOnce
            });
        }

        var savegames = _savegames.Archived(_repo.Id);

        foreach (var savegame in savegames.OrderByDescending(x => x.ArchivedAt).ThenBy(x => x.Name, StringComparer.CurrentCulture).ThenBy(x => x.Id))
        {
            Savegames.Add(new ArchivedItemViewModel(
                savegame.Id, savegame.Name, savegame.ArchivedAt, CanRestore, CanDelete, RestoreSavegameAsync, DeleteSavegameAsync)
            {
                IsHighlighted = savegame.Id == _highlightOnce
            });
        }

        // Used once: a refresh later should not keep re-pointing at where somebody arrived.
        _highlightOnce = null;
    }

    /// <summary>
    /// Reads the archive again from somewhere the user is already standing - a refresh, or a delete
    /// refused because somebody else changed the row. Those all run on the dispatcher, so this one
    /// publishes where it stands.
    /// </summary>
    private async Task ReloadAsync()
    {
        IsLoading = true;

        try
        {
            if (HasProfileSupport)
            {
                await _profileStore.RefreshArchivedAsync(_repo.Id, _lifetime.Token);
            }

            await _savegames.RefreshArchivedAsync(_repo.Id, _lifetime.Token);

            Publish();
        }
        catch (OperationCanceledException)
        {
            // Navigated away.
        }
        catch (Exception exception)
        {
            await _errorReporter.ShowAsync(exception, "reading the repo's archive");
        }
        finally
        {
            IsLoading = false;
            Notify();
        }
    }

    /// <summary>
    /// Restores, and asks for another name where the old one has been taken since.
    /// </summary>
    /// <remarks>
    /// The clash is discovered by trying rather than by checking first: the check would be a second
    /// copy of a rule the server and its filtered index already own, and it would still be racing.
    /// </remarks>
    private async Task RestoreProfileAsync(ArchivedItemViewModel item)
    {
        await RunAsync(async name =>
        {
            await _profileStore.RestoreAsync(_repo.Id, item.Id, name, CancellationToken.None);

            _toasts.Show($"Restored '{name ?? item.Name}'");
        }, item, "profile");
    }

    private async Task RestoreSavegameAsync(ArchivedItemViewModel item)
    {
        await RunAsync(async name =>
        {
            await _savegames.WriteAsync(
                _repo.Id,
                token => _savegamesClient.RestoreSavegameV1Async(_repo.Id, item.Id, new RestoreRequest { Name = name }, token),
                CancellationToken.None);

            _toasts.Show($"Restored '{name ?? item.Name}'");
        }, item, "savegame");
    }

    /// <summary>
    /// One restore, asking for a new name if the first attempt hit the clash the archive deferred.
    /// </summary>
    private async Task RunAsync(Func<string?, Task> restore, ArchivedItemViewModel item, string what)
    {
        IsWorking = true;

        try
        {
            try
            {
                await restore(null);
            }
            catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.NameTaken)
            {
                var renamed = await NameModalViewModel.AskAsync(
                    _modalService,
                    "That name is taken",
                    $"Something else in this repo is called '{item.Name}'. Enter another name for this {what}.",
                    $"{item.Name} (restored)",
                    "Restore",
                    async name =>
                    {
                        try
                        {
                            await restore(name);

                            return null;
                        }
                        catch (ApiException<CustomProblemDetails> again) when (again.Result.Type is ProblemType.NameTaken)
                        {
                            return "That name is taken.";
                        }
                    });

                if (renamed is null)
                {
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            await _errorReporter.ShowAsync(exception, $"restoring an archived {what}");
        }
        finally
        {
            IsWorking = false;
        }
    }

    private async Task DeleteProfileAsync(ArchivedItemViewModel item)
    {
        if (await ConfirmDeleteAsync(item) is false)
        {
            return;
        }

        IsWorking = true;

        try
        {
            await _profileStore.DeleteAsync(_repo.Id, item.Id, CancellationToken.None);

            // The profile is gone, so no game can still be pointed at it. Local state, which the
            // server has no idea about: a game whose active profile is a dangling id reports
            // drift against a mod list nobody can read. An *archived* profile is still tracked -
            // this is the deletion letting go, not the archiving.
            _games.StopTracking(item.Id);

            _toasts.Show($"Deleted '{item.Name}'");
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.ProfileInUseBySavegame)
        {
            // The one thing that outlives archiving: a savegame whose profile is gone cannot be
            // restored.
            await _modalService.Show(ConfirmationModalViewModel.Refusal(
                "A savegame still uses it",
                $"Savegames still use '{item.Name}'. Archive or delete them first."));
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.ProfileChanged)
        {
            await RefuseChangedAsync(item);
        }
        catch (Exception exception)
        {
            await _errorReporter.ShowAsync(exception, "deleting an archived profile");
        }
        finally
        {
            IsWorking = false;
        }
    }

    private async Task DeleteSavegameAsync(ArchivedItemViewModel item)
    {
        if (await ConfirmDeleteAsync(item) is false)
        {
            return;
        }

        IsWorking = true;

        try
        {
            await _savegames.WriteAsync(_repo.Id, token => _savegamesClient.DeleteSavegameV1Async(_repo.Id, item.Id, token), CancellationToken.None);

            _toasts.Show($"Deleted '{item.Name}'");
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.SavegameChanged)
        {
            await RefuseChangedAsync(item);
        }
        catch (Exception exception)
        {
            await _errorReporter.ShowAsync(exception, "deleting an archived savegame");
        }
        finally
        {
            IsWorking = false;
        }
    }

    /// <summary>Somebody else changed it while it was being deleted, so it is shown again as it is now.</summary>
    private async Task RefuseChangedAsync(ArchivedItemViewModel item)
    {
        await _modalService.Show(ConfirmationModalViewModel.Refusal(
            "Not deleted",
            $"Somebody else changed '{item.Name}' at the same time."));

        await ReloadAsync();
    }

    private async Task<bool> ConfirmDeleteAsync(ArchivedItemViewModel item)
    {
        var modal = ConfirmationModalViewModel.ConfirmDelete(item.Name);

        await _modalService.Show(modal);

        return modal.Result;
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(HasSavegames));
        OnPropertyChanged(nameof(IsEmpty));
    }


    public class Factory(IServiceProvider serviceProvider)
    {
        public RepoArchivePageViewModel Create(Repo repo)
            => ActivatorUtilities.CreateInstance<RepoArchivePageViewModel>(serviceProvider, repo);
    }
}

