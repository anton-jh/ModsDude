using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.GameAdapters.DynamicForms;
using ModsDude.Client.Core.GameFiles;
using ModsDude.Client.Core.Import;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Savegames;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Transfers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ModsDude.Client.Core.Tests.Sync;

/// <summary>
/// Just enough of the three endpoints sync reads: the profile's pins, the repo's registered
/// content, and a download link per mod version. Blob storage is a dictionary keyed by the link.
/// </summary>
internal sealed class FakeSyncServer : IProfileModPinsClient, IModsClient, IFilesClient
{
    private readonly List<ProfileModPinDto> _pins = [];
    private readonly List<ModDto> _registered = [];
    private readonly Dictionary<string, byte[]> _blobs = [];
    private readonly Dictionary<Guid, List<ModDto>> _otherRepos = [];
    private readonly HashSet<Guid> _refusedRepos = [];
    private readonly HashSet<string> _lostFiles = [];


    public Guid RepoId { get; } = Guid.NewGuid();
    public Guid ProfileId { get; } = Guid.NewGuid();

    private int _downloadLinksMinted;
    private int _modListFetches;

    public int DownloadLinksMinted => Volatile.Read(ref _downloadLinksMinted);

    /// <summary>Set to hand back bytes that do not match the hash the repo declared.</summary>
    public Func<string, byte[]>? CorruptDownload { get; set; }


    /// <summary>Registers a version in the repo, uploads its bytes, and pins it in the profile.</summary>
    /// <param name="fileName">
    /// What the repo says the file is called. Defaults to the name the id alone produces, which is
    /// what a repo whose mods were imported from lower-cased folders holds.
    /// </param>
    public void Pin(string modId, string version, string content, bool locked = false, string? fileName = null, string? title = null)
    {
        Register(modId, version, content, locked, fileName, title);

        _pins.Add(new ProfileModPinDto
        {
            ModId = modId,
            ModVersionId = version,
            FileName = fileName ?? $"{modId}.zip",
            ContentHash = SyncTestContent.HashOf(content),
            SizeBytes = SyncTestContent.Bytes(content).Length,
            Locked = locked
        });
    }

    /// <summary>
    /// Changes what the repo says a pinned mod's file is called, leaving its bytes alone - what a
    /// re-import from a correctly-cased source does to everybody else's next apply.
    /// </summary>
    public void Rename(string modId, string fileName)
    {
        foreach (var pin in _pins.Where(x => x.ModId == modId))
        {
            pin.FileName = fileName;
        }

        foreach (var version in _registered.Where(x => x.ModId == modId))
        {
            version.FileName = fileName;
        }
    }

    /// <summary>Takes a mod out of the profile, leaving it registered - what switching profiles looks like.</summary>
    public void Unpin(string modId)
        => _pins.RemoveAll(x => x.ModId == modId);

    /// <summary>Registers a version without pinning it - what the repo can reproduce but does not want here.</summary>
    public void Register(string modId, string version, string content, bool locked = false, string? fileName = null, string? title = null)
        => _registered.Add(Describe(modId, version, content, locked, fileName, title));

    /// <summary>A version registered in another repo than the one being applied.</summary>
    public void RegisterIn(Guid repoId, string modId, string version, string content)
    {
        if (_otherRepos.TryGetValue(repoId, out var registered) is false)
        {
            registered = [];
            _otherRepos[repoId] = registered;
        }

        registered.Add(Describe(modId, version, content, locked: false, fileName: null, title: null));
    }

    /// <summary>The server refuses this repo's mod list, as it does for a repo the user lost access to.</summary>
    public void Refuse(Guid repoId) => _refusedRepos.Add(repoId);

    /// <summary>The repo has this mod's version but the server has no file for it.</summary>
    public void LoseFile(string modId) => _lostFiles.Add(modId);

    private ModDto Describe(string modId, string version, string content, bool locked, string? fileName, string? title)
    {
        var hash = SyncTestContent.HashOf(content);

        _blobs[$"{modId}/{version}"] = SyncTestContent.Bytes(content);

        return new ModDto
        {
            ModId = modId,
            VersionId = version,
            SequenceNumber = _registered.Count,
            DisplayName = title ?? modId,
            Description = "",
            FileName = fileName ?? $"{modId}.zip",
            ContentHash = hash,
            SizeBytes = SyncTestContent.Bytes(content).Length,
            Locked = locked,
            Attributes = [],
            Images = [],
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow
        };
    }

    public byte[] Blob(string link) => _blobs[link];


    /// <summary>What the head is, for the client that asks for no revision in particular.</summary>
    public int HeadRevision { get; set; } = 1;

    /// <summary>Every revision the client asked for, null being "whatever head is".</summary>
    public List<int?> RevisionsRequested { get; } = [];


    /// <summary>
    /// The mod list at one revision. The pins are the same whichever is asked for - sync
    /// reads a list and not a history - but the number is answered back exactly as the real endpoint
    /// does, so a client that hardcodes head cannot pass by accident.
    /// </summary>
    public Task<GetProfileModPinsResponse> GetProfileModPinsV1Async(Guid repoId, Guid profileId, int? revision = null, CancellationToken cancellationToken = default)
    {
        RevisionsRequested.Add(revision);

        return Task.FromResult(new GetProfileModPinsResponse
        {
            Revision = revision ?? HeadRevision,
            IsHead = (revision ?? HeadRevision) == HeadRevision,
            Pins = [.. _pins]
        });
    }

    /// <summary>How many times the repo's mod list was asked for - the fetch a re-apply should never pay for.</summary>
    public int ModListFetches => Volatile.Read(ref _modListFetches);

    /// <summary>Everything, every time: nothing here is ever deleted, so the whole list is a correct answer to any read.</summary>
    public Task<GetModsResponse> GetModsV1Async(Guid repoId, long? after = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var fetches = Interlocked.Increment(ref _modListFetches);

        if (_refusedRepos.Contains(repoId))
        {
            throw Problem(403, ProblemType.InsufficientRepoAccess);
        }

        IEnumerable<ModDto> registered = repoId == RepoId ? _registered : _otherRepos.GetValueOrDefault(repoId) ?? [];

        return Task.FromResult(new GetModsResponse { Mods = [.. registered], Deleted = [], Sequence = fetches, HasMore = false });
    }

    public Task<CreateModDownloadLinkResponse> CreateModDownloadLinkV1Async(CreateModDownloadLinkRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _downloadLinksMinted);

        if (_lostFiles.Contains(request.ModId))
        {
            throw Problem(400, ProblemType.FileNotFound);
        }

        return Task.FromResult(new CreateModDownloadLinkResponse { Link = $"{request.ModId}/{request.VersionId}" });
    }

    private static ApiException<CustomProblemDetails> Problem(int status, ProblemType type)
        => new("Refused", status, null, new Dictionary<string, IEnumerable<string>>(), new CustomProblemDetails { Type = type }, null);


    public Task DeleteModV1Async(Guid repoId, string modId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task SetModsHiddenV1Async(Guid repoId, SetModsHiddenRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task DeleteModVersionV1Async(Guid repoId, string modId, string versionId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<ModDto> RegisterModV1Async(Guid repoId, RegisterModRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<ModPinsDto> GetModPinsV1Async(Guid repoId, string modId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<ModPinsDto> GetModVersionPinsV1Async(Guid repoId, string modId, string versionId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<GetModUsageResponse> GetModUsageV1Async(Guid repoId, string? cursor = null, int? limit = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<GetModVersionsResponse> GetModVersionsV1Async(Guid repoId, string modId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<MoveModVersionResponse> MoveModVersionV1Async(Guid repoId, string modId, string versionId, MoveModVersionRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<ModDto> SetModVersionMetadataV1Async(Guid repoId, string modId, string versionId, ModMetadataDto request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<ModDto> SetModVersionImagesV1Async(Guid repoId, string modId, string versionId, SetModVersionImagesRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<CreateModUploadLinkResponse> CreateModUploadLinkV1Async(CreateModUploadLinkRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<CreateSavegameDownloadLinkResponse> CreateSavegameDownloadLinkV1Async(CreateSavegameDownloadLinkRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
    public Task<CreateSavegameUploadLinkResponse> CreateSavegameUploadLinkV1Async(CreateSavegameUploadLinkRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}


internal sealed class FakeModFileDownloader(FakeSyncServer server) : IModFileDownloader
{
    private int _downloads;

    public int Downloads => Volatile.Read(ref _downloads);

    /// <summary>Raised before each download, so a test can cancel exactly mid-fetch.</summary>
    public Action? BeforeDownload { get; set; }


    public Task<ModFileDownload> OpenAsync(string link, IProgress<long>? bytesReceived, TransferPriority priority, CancellationToken cancellationToken)
    {
        BeforeDownload?.Invoke();
        Interlocked.Increment(ref _downloads);

        var bytes = server.CorruptDownload?.Invoke(link) ?? server.Blob(link);

        return Task.FromResult(new ModFileDownload(new MemoryStream(bytes), bytes.Length, new Nothing()));
    }


    private sealed class Nothing : IDisposable
    {
        public void Dispose() { }
    }
}


/// <summary>
/// A mod folder of files whose contents carry their own version, so the adapter reads the version off
/// the file the way a real one reads it out of the archive's metadata - and two builds can therefore
/// call themselves the same version.
/// </summary>
internal sealed class FakeModFolderAdapter(string modFolder, bool supportsHardlinks) : ILocalModAdapter
{
    /// <summary>Settable, so a test can change what the target allows between two applies.</summary>
    public ModTarget Target { get; set; } = new(new TargetKey("mods"), "Mod folder", modFolder) { SupportsHardlinks = supportsHardlinks };

    public ModTargets ModTargets => new(Target);

    public SavegameCompatibilityPolicy SavegameCompatibility { get; } = new(1, 1, 5, 50);

    public int MetadataRevision => 1;

    public Task<ModMetadata?> ReadMetadataAsync(string path, CancellationToken cancellationToken)
        => Task.FromResult<ModMetadata?>(new ModMetadata([], []));


    /// <summary>Every file the adapter has opened, by name - which is what a scan costs.</summary>
    public ConcurrentBag<string> Opened { get; } = [];

    /// <summary>The mod a file stem names. The stem itself unless a test says otherwise.</summary>
    public Func<string, string> ModNameOf { get; set; } = x => x;

    /// <summary>The file a mod gets, where a test names it some other way than the usual.</summary>
    public Func<ModLayoutMod, string>? PlaceAs { get; set; }


    public Task<IEnumerable<LocalMod>> GetInstalledMods(ModTarget target, Func<string, bool> skip, CancellationToken cancellationToken)
        => Read(target.Path, skip);

    public Task<IEnumerable<LocalMod>> GetModsFromFolder(string path, CancellationToken cancellationToken)
        => Read(path, _ => false);

    public async Task<LocalMod?> ReadModFileAsync(string path, CancellationToken cancellationToken)
        => (await Read(Path.GetDirectoryName(path)!, x => x != path)).SingleOrDefault();

    private Task<IEnumerable<LocalMod>> Read(string path, Func<string, bool> skip)
    {
        var mods = new List<LocalMod>();

        foreach (var file in Directory.EnumerateFiles(path, "*.zip").Where(x => skip(x) is false))
        {
            Opened.Add(Path.GetFileName(file));

            var content = File.ReadAllText(file);

            if (SyncTestContent.TryReadVersion(content) is not string version)
            {
                // Not a readable mod - a readme, a half-finished download. Skipped, exactly as the
                // real adapter skips anything it cannot parse.
                continue;
            }

            var info = new FileInfo(file);
            var name = ModNameOf(Path.GetFileNameWithoutExtension(file));

            mods.Add(new LocalMod(
                ModKey.From(name),
                ModVersionKey.From(version),
                name,
                "",
                () => File.OpenRead(file))
            {
                FilePath = file,
                FileLength = info.Length
            });
        }

        return Task.FromResult<IEnumerable<LocalMod>>(mods);
    }

    /// <summary>The other files the layout asks to have changed. None unless a test sets it.</summary>
    public Func<ModLayoutContext, IReadOnlyList<GameFileEdit>> ManagedFiles { get; set; } = _ => [];

    public ModLayout Layout(ModLayoutContext context)
        => new(
            [.. context.Desired.Select(x => new ModPlacement(x.ModId, PlaceAs?.Invoke(x) ?? x.FileName?.Value ?? x.InstalledFileName ?? $"{x.ModId.Value}.zip"))],
            ManagedFiles(context));

    public ILocalModAdapter WithLocalSettings(string serializedLocalSettings) => this;
    public ILocalModAdapter WithLocalSettings(DynamicForm localSettings) => this;
}


internal sealed class FakeStoreProvider(ContentStore serving, params ContentStore[] others) : IContentStoreProvider
{
    public ContentStore GetStoreServing(string path) => serving;

    public IReadOnlyList<ContentStore> GetAllStores() => [serving, .. others];
}


internal sealed class FakeRecycleBin(bool available = true) : IRecycleBin
{
    public List<string> Recycled { get; } = [];

    public bool IsAvailableFor(string path) => available;

    public bool TryRecycle(string path)
    {
        if (available is false)
        {
            return false;
        }

        // The real bin keeps the bytes; the test only needs to know the file left by a route the
        // user can undo. A folder is recorded by its path, a file by its contents.
        if (Directory.Exists(path))
        {
            Recycled.Add(path);
            Directory.Delete(path, recursive: true);

            return true;
        }

        Recycled.Add(File.ReadAllText(path));
        File.Delete(path);

        return true;
    }
}


internal sealed class FakeModFolders(params GameModFolder[] folders) : IModFolders
{
    public IReadOnlyList<GameModFolder> GetAll() => folders;
}


/// <summary>Finds nothing, and records what it was told to mark suspect.</summary>
internal sealed class FakeStoreIntegrity : IStoreIntegrityService
{
    public event EventHandler? Changed { add { } remove { } }

    public IReadOnlyList<CorruptedBlob> Found => [];

    public List<string> MarkedSuspect { get; } = [];

    public Task<IReadOnlyList<CorruptedBlob>> CheckAsync(ModTargetRef target, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<CorruptedBlob>>([]);

    public void MarkSuspect(ContentStore store, IReadOnlySet<string> hashes) => MarkedSuspect.AddRange(hashes.Order(StringComparer.Ordinal));
}


/// <summary>
/// What the sync engine knows about savegames, over a list of holds a test writes directly.
/// </summary>
/// <remarks>
/// <para>
/// The rules themselves are not faked - <see cref="SavegameHoldRules"/> is pure and is the same code
/// the app runs, so a test that stubbed the answers would prove only that the stub was consulted.
/// What is replaced is the binding store behind them.
/// </para>
/// <para>
/// The observation records the revision the manifest said this folder was on at the moment it was
/// asked, which is the whole of what the ordering guarantees. Reading the manifest rather than
/// counting calls is the point: "observed before the manifest was rewritten" is not a fact about call
/// order that a test can see from outside - it is a fact about which revision the observer could
/// still have read, and that is the number play gets attributed to.
/// </para>
/// </remarks>
internal sealed class FakeHeldSavegames(SyncManifestStore manifests)
    : IHeldSavegames, ISavegamePlayAttribution, ISavegameDriftCheck
{
    private readonly List<SavegameCheckoutBinding> _held = [];
    private readonly List<SavegameDrift> _drift = [];


    /// <summary>What the folder was on at each observation, oldest first. Null is "never synced".</summary>
    public List<int?> Observed { get; } = [];

    /// <summary>Which folder each observation was about, so a test can say it was this one's.</summary>
    public List<ModTargetRef> ObservedTargets { get; } = [];


    /// <summary>
    /// Records that this game is holding a savegame following one profile.
    /// </summary>
    /// <param name="targetRevision">A number makes it past, pinned there; null makes it current.</param>
    public void Hold(GameIdentity game, Guid profileId, int? targetRevision = null)
        => Add(profileId, targetRevision);

    /// <summary>One following no mod list, which claims nothing about the folder.</summary>
    public void HoldWithNoProfile(GameIdentity game) => Add(null, null);


    /// <remarks>
    /// Reads the manifest the same way the real one does - this folder's own, by the key the apply
    /// is about - so what is observed is the revision the folder being rewritten was still on.
    /// </remarks>
    public Task ObserveAsync(ModTargetRef target, CancellationToken ct)
    {
        Observed.Add(manifests.TryRead(target)?.ProfileRevision);
        ObservedTargets.Add(target);

        return Task.CompletedTask;
    }

    public SavegameCheckoutBinding Observe(GameIdentity game, SavegameCheckoutBinding binding, string currentContentHash)
        => throw new NotSupportedException();

    public int? FindPlayedRevision(GameIdentity game, SavegameCheckoutBinding binding)
        => throw new NotSupportedException();

    public int? GetPlayedRevision(Game game, Guid savegameId)
        => throw new NotSupportedException();

    public int? GetRequiredRevision(GameIdentity game, Guid profileId)
        => SavegameHoldRules.RequiredRevision(_held, profileId);

    public SavegameApplyDecision DecideApply(GameIdentity game, Guid profileId, int? revision)
        => SavegameHoldRules.DecideApply(_held, profileId, revision);

    public SavegameCheckoutBinding? FindProfileHold(GameIdentity game)
        => SavegameHoldRules.FindProfileHold(_held);

    public SavegameKeepPlan DecideKeepPublished(Game game, Guid repoId, Guid? profileId)
        => SavegameHoldRules.DecideKeepPublished(_held, game.ActiveProfile, repoId, profileId);

    /// <summary>
    /// Whatever a test put there, which is nothing by default: what the notice <em>says</em> about a
    /// held slot is <see cref="SavegameDriftRules"/>'s and is exercised where that lives. What is
    /// worth reaching from here is which folder each answer is about, since that is what the monitor
    /// has to place it by.
    /// </summary>
    public Task<IReadOnlyList<SavegameDrift>> CheckDriftAsync(GameIdentity game, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SavegameDrift>>([.. _drift]);

    /// <summary>Records that a save held in one of this game's folders has drifted.</summary>
    public void Drifted(SavegameSlotRef slot)
        => _drift.Add(new SavegameDrift(Guid.NewGuid(), Guid.NewGuid(), slot, SavegameDriftKind.UncheckedInPlay));


    private void Add(Guid? profileId, int? targetRevision)
        => _held.Add(new SavegameCheckoutBinding(
            Guid.NewGuid(), Guid.NewGuid(), Keys.Slot("savegame1"), 1, "aaaa", DateTimeOffset.UtcNow)
        {
            ProfileId = profileId,
            ProfileRevision = targetRevision ?? 1,
            TargetRevision = targetRevision
        });
}


internal static class SyncTestContent
{
    private const string _separator = "|";


    /// <summary>A mod file's bytes: the version it declares, then whatever makes this build different.</summary>
    public static string File(string version, string build) => $"{version}{_separator}{build}";

    public static string? TryReadVersion(string content)
        => content.Split(_separator) is [var version, _] ? version : null;

    public static byte[] Bytes(string content) => Encoding.UTF8.GetBytes(content);

    public static string HashOf(string content) => ModContentHasher.Format(SHA256.HashData(Bytes(content)));
}


internal sealed class FakeDriftCandidates(params DriftCandidate[] candidates) : IDriftCandidateSource
{
    public IReadOnlyList<DriftCandidate> GetDriftCandidates() => candidates;
}


/// <summary>Mod folders with nothing in them twice, for maintenance tests about the store alone.</summary>
internal sealed class NoDuplicates : IModFolderDuplicates
{
    public IReadOnlyList<ModFolderDuplicate> Find(ContentStore store, IReadOnlyList<ContentStoreEntry> entries) => [];

    public Task<DuplicateLinkResult> LinkAsync(ContentStore store, IReadOnlyList<ModFolderDuplicate> duplicates, Action finished, CancellationToken cancellationToken)
        => Task.FromResult(new DuplicateLinkResult(0, 0, 0, []));
}


internal sealed class FakeModTargetAdapters(Func<ModTargetRef, ResolvedModTarget?> find) : IModTargetAdapters
{
    public ResolvedModTarget? Find(ModTargetRef target) => find(target);
}


/// <summary>A managed-file check with no adapter to ask, for drift tests about everything else.</summary>
internal sealed class FakeManagedFileDriftCheck : IManagedFileDriftCheck
{
    public static FakeManagedFileDriftCheck None { get; } = new();

    public IReadOnlyList<PlannedFileEdit>? FindOutOfLine(SyncManifest manifest) => null;
}


/// <summary>An added-file check that reads every added file as a mod, unless a test names the ones that are not.</summary>
internal sealed class FakeAddedModCheck(params string[] notMods) : IAddedModCheck
{
    public static FakeAddedModCheck AllMods { get; } = new();

    public Task<IReadOnlyList<string>> FindModsAsync(SyncManifest manifest, IReadOnlyList<string> fileNames, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<string>>([.. fileNames.Where(x => notMods.Contains(x, StringComparer.OrdinalIgnoreCase) is false)]);
}
