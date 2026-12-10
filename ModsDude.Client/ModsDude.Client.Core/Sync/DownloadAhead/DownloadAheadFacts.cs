using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Savegames;
using ModsDude.Client.Core.Services;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <inheritdoc cref="IDownloadAheadFacts"/>
public sealed class DownloadAheadFacts : IDownloadAheadFacts, IDisposable
{
    private readonly IDriftCandidateSource _candidates;
    private readonly IHeldSavegames _heldSavegames;
    private readonly IProfileStore _profileStore;
    private readonly IKnownRepos _knownRepos;
    private readonly IGameRepository _games;
    private readonly ISavegameBindingStore _bindings;
    private readonly IModSyncService _sync;


    public DownloadAheadFacts(
        IDriftCandidateSource candidates,
        IHeldSavegames heldSavegames,
        IProfileStore profileStore,
        IKnownRepos knownRepos,
        IGameRepository games,
        ISavegameBindingStore bindings,
        IModSyncService sync)
    {
        _candidates = candidates;
        _heldSavegames = heldSavegames;
        _profileStore = profileStore;
        _knownRepos = knownRepos;
        _games = games;
        _bindings = bindings;
        _sync = sync;

        _profileStore.Changed += OnProfilesChanged;
        _games.GameChanged += OnChanged;
        _bindings.BindingsChanged += OnChanged;
        _sync.ModFolderChanged += OnModFolderChanged;
    }


    public event EventHandler? Changed;


    public IReadOnlyList<DriftCandidate> GetCandidates() => _candidates.GetDriftCandidates();

    public int? GetRequiredRevision(GameIdentity game, Guid profileId) => _heldSavegames.GetRequiredRevision(game, profileId);

    public int? GetHeadRevision(ActiveProfile profile) => _profileStore.GetHeadRevision(profile);

    public string? GetProfileName(Guid repoId, Guid profileId) => _profileStore.Find(repoId, profileId)?.Name;

    public bool IsRepoGone(Guid repoId) => _knownRepos.IsGone(repoId);

    public void Dispose()
    {
        _profileStore.Changed -= OnProfilesChanged;
        _games.GameChanged -= OnChanged;
        _bindings.BindingsChanged -= OnChanged;
        _sync.ModFolderChanged -= OnModFolderChanged;
    }


    private void OnChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnProfilesChanged(Guid repoId) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnModFolderChanged(string modFolder) => Changed?.Invoke(this, EventArgs.Empty);
}
