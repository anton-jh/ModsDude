using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.GameAdapters.DynamicForms;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Stores;
using System.Collections.Frozen;
using System.Collections.ObjectModel;

namespace ModsDude.Client.Core.Repos;
public class RepoStore(
    IReposClient repoClient,
    IGameAdapterIndex gameAdapterIndex,
    IGameRepository gameRepository,
    IStoreDispatcher dispatcher,
    ILogger<RepoStore> logger)
    : IRepoStore
{
    private readonly StoreLoads<WholeList> _loads = new(dispatcher, logger);

    public event Action<Guid>? RepoCreated;

    public ObservableCollection<Repo> Repos { get; } = [];

    public ObservableCollection<UnsupportedRepo> UnsupportedRepos { get; } = [];

    public bool HasLoaded { get; private set; }

    /// <summary>
    /// The ids in <see cref="Repos"/> and <see cref="UnsupportedRepos"/>, or null before the list has
    /// been read. A snapshot replaced whole, because <see cref="IsGone"/> is asked off the UI thread while the collection is not
    /// safe to read there.
    /// </summary>
    private volatile FrozenSet<Guid>? _knownIds;


    public bool IsGone(Guid repoId)
        => _knownIds is FrozenSet<Guid> known && known.Contains(repoId) is false;

    public Task RefreshRepos(CancellationToken cancellationToken)
        => _loads.RefreshAsync(default, repoClient.GetMyReposV1Async, ApplyList, cancellationToken);

    private void ApplyList(ICollection<RepoMembershipDto> reposFromApi)
    {
        var byId = reposFromApi.ToDictionary(x => x.Repo.Id);

        // Reconciled rather than rebuilt. Clearing would discard every menu entry and every open
        // page built from these repos, and each Repo holds a synchronizer subscribed to the
        // machine's game list that has to be disposed exactly when the repo really goes away.
        for (var i = Repos.Count - 1; i >= 0; i--)
        {
            if (!byId.ContainsKey(Repos[i].Id))
            {
                Remove(Repos[i]);
            }
        }

        List<UnsupportedRepo> unsupported = [];
        List<Repo> demoted = [];

        foreach (var dto in reposFromApi)
        {
            if (FindRepo(dto.Repo.Id) is Repo existing)
            {
                if (TryApply(existing, dto) is false)
                {
                    demoted.Add(existing);
                    unsupported.Add(UnsupportedRepo.From(dto.Repo));
                }
            }
            else if (MapRepoModel(dto) is Repo mapped)
            {
                Add(mapped);
            }
            else
            {
                unsupported.Add(UnsupportedRepo.From(dto.Repo));
            }
        }

        // Listed as unsupported before leaving the list, so a demoted repo is never briefly gone.
        SyncUnsupported(unsupported);

        foreach (var repo in demoted)
        {
            Remove(repo);
        }

        foreach (var repo in Repos)
        {
            CatchUpGame(repo);
        }

        // Last, so that a listener woken by the collection changing above sees the list before it
        // sees the flag saying the list is complete.
        HasLoaded = true;
        PublishKnownIds();
    }

    /// <summary>
    /// Brings the game a repo is about up to date with this machine: connects it where it
    /// <see cref="GameRepository.ConnectsAutomatically">connects automatically</see> and has turned up
    /// since the last look, and otherwise catches its folders up with wherever they have moved - see
    /// <see cref="GameRepository.RefreshTargets"/>. Here because this is the first moment there are
    /// adapters to ask, and it comes round again on every refresh.
    /// </summary>
    /// <remarks>
    /// Best-effort: a game that cannot be connected or asked right now stays as it was. Not being
    /// installed is the ordinary reason, and the repo's Overview says so; anything else is logged.
    /// </remarks>
    private void CatchUpGame(Repo repo)
    {
        try
        {
            if (gameRepository.Find(repo.Scope) is Game game)
            {
                if (gameRepository.RefreshTargets(game, repo.Adapter) is (TargetRefresh.Busy or TargetRefresh.HoldsSavegame) and var outcome)
                {
                    logger.LogInformation("Left the folders of the game of repo {Repo} as they were: {Outcome}", repo.Id, outcome);
                }
            }
            else
            {
                gameRepository.ConnectAutomatically(repo.Adapter);
            }
        }
        catch (UserFriendlyException exception)
        {
            logger.LogInformation("Left the game of repo {Repo} as it was: {Reason}", repo.Id, exception.DeveloperMessage);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not bring the game of repo {Repo} up to date with this machine.", repo.Id);
        }
    }

    public async Task CreateRepo(Guid requestId, string name, string adapterId, DynamicForm baseSettings, CancellationToken cancellationToken)
    {
        var request = new CreateRepoRequest()
        {
            RequestId = requestId,
            Name = name,
            AdapterId = adapterId,
            AdapterConfiguration = baseSettings.Serialize(),
        };

        try
        {
            await _loads.WriteAsync(
                default,
                ct => repoClient.CreateRepoV1Async(request, ct),
                repo =>
                {
                    // A read that crossed this write may have brought it in already.
                    if (IsListed(repo.Id) is false)
                    {
                        // The creator is the repo's first Admin, so the response carries everything the list needs.
                        AddFromServer(new RepoMembershipDto()
                        {
                            Repo = repo,
                            MembershipLevel = RepoMembershipLevel.Admin
                        });
                    }

                    if (FindRepo(repo.Id) is not null)
                    {
                        RepoCreated?.Invoke(repo.Id);
                    }
                },
                cancellationToken);
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.NoFreeTag)
        {
            throw NameTaken(exception);
        }
    }

    public Task<RepoMembershipDto> Join(Func<CancellationToken, Task<RepoMembershipDto>> redeem, CancellationToken cancellationToken)
        => _loads.WriteAsync(
            default,
            redeem,
            membership =>
            {
                if (IsListed(membership.Repo.Id))
                {
                    return;
                }

                if (AddFromServer(membership) is not null)
                {
                    RepoCreated?.Invoke(membership.Repo.Id);
                }
            },
            cancellationToken);

    public async Task Update(Repo repo, string name, DynamicForm baseSettings, CancellationToken cancellationToken)
    {
        var request = new UpdateRepoRequest()
        {
            Name = name,
            AdapterConfiguration = baseSettings.Serialize(),
            ExpectedVersion = repo.Version
        };

        try
        {
            await _loads.WriteAsync(default, ct => repoClient.UpdateRepoV1Async(repo.Id, request, ct), repo.Apply, cancellationToken);
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.RepoChanged)
        {
            // So that looking again shows what somebody else changed. Not reading it is no reason to
            // hide why the change was refused.
            try
            {
                await RefreshRepos(cancellationToken);
            }
            catch (Exception refresh) when (refresh is not OperationCanceledException)
            {
                logger.LogWarning(refresh, "Could not read the repos again after a change to repo {Repo} was refused.", repo.Id);
            }

            throw new UserFriendlyException("Somebody else changed this repo", inner: exception) { Hint = "Reload and try again." };
        }
        catch (ApiException<CustomProblemDetails> exception) when (exception.Result.Type is ProblemType.NoFreeTag)
        {
            throw NameTaken(exception);
        }
    }

    private static UserFriendlyException NameTaken(Exception inner)
        => new("Too many repos have this name", inner: inner) { Hint = "Choose another name." };

    /// <summary>
    /// Every repo here came out of one account's memberships, so a different user starts from an
    /// empty list rather than from one the next refresh would have to contradict.
    /// </summary>
    public void ClearUserState()
    {
        _loads.Reset();

        for (var i = Repos.Count - 1; i >= 0; i--)
        {
            Remove(Repos[i]);
        }

        UnsupportedRepos.Clear();

        // Back to "not asked yet", which is what this now is: the new account's repos are unknown
        // rather than known to be none, and a notice reading the difference must not answer for the
        // account that just left.
        HasLoaded = false;
        PublishKnownIds();
    }

    public Task DeleteRepo(Guid id, CancellationToken cancellationToken)
        => _loads.WriteAsync(default, ct => repoClient.DeleteRepoV1Async(id, ct), () => RemoveIfHeld(id), cancellationToken);

    public Task ArchiveRepo(Guid id, CancellationToken cancellationToken)
        => _loads.WriteAsync(default, ct => repoClient.ArchiveRepoV1Async(id, ct), () => RemoveIfHeld(id), cancellationToken);

    public async Task RestoreRepo(Guid id, CancellationToken cancellationToken)
    {
        await repoClient.RestoreRepoV1Async(id, cancellationToken);

        // Refetched rather than constructed here: a Repo wraps a membership, hydrates an adapter and
        // holds a collection synchronizer, and half-building one from a restore response is how the
        // two get to disagree.
        await RefreshRepos(cancellationToken);
    }

    public async Task<IReadOnlyList<RepoMembershipDto>> GetArchivedRepos(CancellationToken cancellationToken)
    {
        return [.. await repoClient.GetArchivedReposV1Async(cancellationToken)];
    }


    private Repo? FindRepo(Guid id)
    {
        return Repos.FirstOrDefault(x => x.Id == id);
    }

    private bool IsListed(Guid id)
    {
        return FindRepo(id) is not null || UnsupportedRepos.Any(x => x.Id == id);
    }

    private void RemoveIfHeld(Guid id)
    {
        if (FindRepo(id) is Repo held)
        {
            Remove(held);
        }

        if (UnsupportedRepos.FirstOrDefault(x => x.Id == id) is UnsupportedRepo unsupported)
        {
            UnsupportedRepos.Remove(unsupported);
            PublishKnownIds();
        }
    }

    /// <summary>
    /// Lists a repo the server has just answered with, as a <see cref="Repo"/> where this build can
    /// build its adapter and as an <see cref="UnsupportedRepo"/> where it can't.
    /// </summary>
    private Repo? AddFromServer(RepoMembershipDto membership)
    {
        if (MapRepoModel(membership) is not Repo repo)
        {
            UnsupportedRepos.Add(UnsupportedRepo.From(membership.Repo));
            PublishKnownIds();

            return null;
        }

        Add(repo);

        // Before the shell navigates to it, so it opens with its game already there.
        CatchUpGame(repo);

        return repo;
    }

    /// <summary>
    /// Folds a read into a listed repo. False, changing nothing, where its base settings changed into
    /// something this build can't read.
    /// </summary>
    private bool TryApply(Repo existing, RepoMembershipDto dto)
    {
        if (existing.AdapterConfiguration != dto.Repo.AdapterConfiguration && ResolveAdapter(dto.Repo) is null)
        {
            return false;
        }

        existing.Apply(dto);

        return true;
    }

    private void SyncUnsupported(List<UnsupportedRepo> unsupported)
    {
        var sorted = unsupported
            .OrderBy(x => x.Name, NaturalOrder.Comparer)
            .ThenBy(x => x.Id)
            .ToList();

        if (UnsupportedRepos.SequenceEqual(sorted))
        {
            return;
        }

        UnsupportedRepos.Clear();

        foreach (var repo in sorted)
        {
            UnsupportedRepos.Add(repo);
        }
    }

    private void Add(Repo repo)
    {
        Repos.Add(repo);
        PublishKnownIds();
    }

    private void Remove(Repo repo)
    {
        Repos.Remove(repo);
        repo.Dispose();
        PublishKnownIds();
    }

    /// <summary>
    /// Unsupported repos count as known: their local state, such as a held savegame, still belongs to a
    /// repo this account is in.
    /// </summary>
    private void PublishKnownIds()
    {
        _knownIds = HasLoaded ? Repos.Select(x => x.Id).Concat(UnsupportedRepos.Select(x => x.Id)).ToFrozenSet() : null;
    }

    private Repo? MapRepoModel(RepoMembershipDto repoMembership)
    {
        return ResolveAdapter(repoMembership.Repo) is IBaseGameAdapter adapter
            ? new Repo(repoMembership, adapter, this, gameRepository)
            : null;
    }

    /// <remarks>
    /// Logged only the first time a repo turns out unsupported, since every later read finds the same.
    /// </remarks>
    private IBaseGameAdapter? ResolveAdapter(RepoDto repo)
    {
        var alreadyUnsupported = UnsupportedRepos.Any(x => x.Id == repo.Id);

        if (GameAdapterId.TryParse(repo.AdapterId, out var id) is false || gameAdapterIndex.Find(id) is not IGameAdapter adapter)
        {
            if (alreadyUnsupported is false)
            {
                logger.LogWarning("Repo {Repo} uses game adapter {Adapter}, which this build does not have.", repo.Id, repo.AdapterId);
            }

            return null;
        }

        try
        {
            return adapter.WithBaseSettings(repo.AdapterConfiguration);
        }
        catch (Exception exception)
        {
            if (alreadyUnsupported is false)
            {
                logger.LogWarning(exception, "Could not read the base settings of repo {Repo} for game adapter {Adapter}.", repo.Id, repo.AdapterId);
            }

            return null;
        }
    }
}
