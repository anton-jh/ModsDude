using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.GameAdapters.DynamicForms;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Tests.Sync;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ModsDude.Client.Core.Tests.Mods;

public class ModMetadataBackfillTests : IDisposable
{
    private static readonly Guid _repoA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid _repoB = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private readonly TempDirectory _temp = new("metadata-backfill");
    private readonly ContentStore _store;
    private readonly FakeModStore _mods = new();
    private readonly FakeMetadataClient _server = new();
    private readonly FakeMetadataAdapter _adapter = new();
    private readonly RecordingLogger<ModMetadataBackfill> _log = new();
    private readonly ModMetadataBackfill _backfill;


    public ModMetadataBackfillTests()
    {
        _store = new ContentStore(Path.GetPathRoot(_temp.Path)!, _temp.CreateSubdirectory("store"), long.MaxValue);
        _backfill = new ModMetadataBackfill(_mods, new FakeStoreProvider(_store), _server, _log);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _temp.Dispose();
    }


    [Fact]
    public async Task Plans_only_held_versions_below_the_adapters_revision_in_repos_it_can_write_to()
    {
        var held = await StoreAsync("held");
        var newer = await StoreAsync("newer");

        _mods.Add(_repoB, Version("b_mod", held, revision: 0));
        _mods.Add(_repoA, Version("current", newer, revision: 1));
        _mods.Add(_repoA, Version("not_held", Hash("nobody has this"), revision: 0));
        _mods.Add(_repoA, Version("a_mod", held, revision: 0));

        var guestRepo = Guid.NewGuid();
        _mods.Add(guestRepo, Version("guest", held, revision: 0));
        var noModsRepo = Guid.NewGuid();
        _mods.Add(noModsRepo, Version("no_mods", held, revision: 0));

        var items = await _backfill.PlanAsync(
        [
            Repo(_repoB),
            Repo(guestRepo, RepoMembershipLevel.Guest),
            Repo(_repoA),
            new ModMetadataBackfillRepo(noModsRepo, "No mods", RepoMembershipLevel.Member, null)
        ], CancellationToken.None);

        Assert.Equal([(_repoA, "a_mod"), (_repoB, "b_mod")], items.Select(x => (x.Repo.Id, x.Version.ModId)));
        Assert.Equal(_store.GetBlobPath(held), items[0].FilePath);
    }

    [Fact]
    public async Task Nothing_is_planned_without_a_marked_store()
    {
        _mods.Add(_repoA, Version("a_mod", Hash("x"), revision: 0));

        Assert.Empty(await _backfill.PlanAsync([Repo(_repoA)], CancellationToken.None));
    }

    [Fact]
    public async Task Sends_the_fitted_metadata_at_the_adapters_revision_and_refreshes_the_repo()
    {
        var hash = await StoreAsync("vehicle");
        _adapter.Metadata[hash] = new ModMetadata(
            [new("kind", "vehicle"), new("brand", new string('b', 40))],
            [ModKey.From("z_mod"), ModKey.From("a_mod"), ModKey.From("b_mod"), ModKey.From("b_mod")]);
        _mods.Add(_repoA, Version("a_mod", hash, revision: 0));

        var progress = new List<ModMetadataBackfillProgress>();
        var items = await _backfill.PlanAsync([Repo(_repoA)], CancellationToken.None);
        await _backfill.RunAsync(items, new SyncProgress<ModMetadataBackfillProgress>(progress.Add), CancellationToken.None);

        var write = Assert.Single(_server.Writes);
        Assert.Equal((_repoA, "a_mod", "1.0"), (write.RepoId, write.ModId, write.VersionId));
        Assert.Equal(1, write.Request.Revision);
        Assert.Equal([("kind", "vehicle"), ("brand", new string('b', 32))], write.Request.Attributes.Select(x => (x.Key, x.Value)));
        Assert.Equal(["b_mod", "z_mod"], write.Request.Dependencies);
        Assert.Equal([new ModMetadataBackfillProgress(1, 1, "Repo")], progress);
        Assert.Equal([_repoA], _mods.Refreshed);
    }

    [Fact]
    public async Task A_refused_or_unreadable_version_is_skipped_and_the_rest_carry_on()
    {
        var refused = await StoreAsync("refused");
        var unreadable = await StoreAsync("unreadable");
        var notAMod = await StoreAsync("not a mod");
        var fine = await StoreAsync("fine");

        _adapter.Metadata[refused] = new ModMetadata([new("kind", "map")], []);
        _adapter.Failures[unreadable] = new InvalidDataException("damaged");
        _adapter.Metadata[fine] = new ModMetadata([new("kind", "vehicle")], []);
        _server.Refuse("refused_mod");

        _mods.Add(_repoA, Version("refused_mod", refused, revision: 0));
        _mods.Add(_repoA, Version("unreadable_mod", unreadable, revision: 0));
        _mods.Add(_repoA, Version("not_a_mod", notAMod, revision: 0));
        _mods.Add(_repoB, Version("fine_mod", fine, revision: 0));

        var items = await _backfill.PlanAsync([Repo(_repoA), Repo(_repoB)], CancellationToken.None);
        await _backfill.RunAsync(items, new SyncProgress<ModMetadataBackfillProgress>(_ => { }), CancellationToken.None);

        Assert.Equal(["fine_mod"], _server.Writes.Select(x => x.ModId));
        Assert.Equal([_repoB], _mods.Refreshed);
        Assert.Equal(3, _log.Entries.Count(x => x.Level == Microsoft.Extensions.Logging.LogLevel.Warning));
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_ends_the_run()
    {
        var hash = await StoreAsync("a");
        _adapter.Metadata[hash] = new ModMetadata([new("kind", "map")], []);
        _mods.Add(_repoA, Version("a_mod", hash, revision: 0));
        _server.Failure = new HttpRequestException("offline");

        var items = await _backfill.PlanAsync([Repo(_repoA)], CancellationToken.None);

        await Assert.ThrowsAsync<HttpRequestException>(() => _backfill.RunAsync(items, new SyncProgress<ModMetadataBackfillProgress>(_ => { }), CancellationToken.None));
        Assert.Empty(_mods.Refreshed);
    }

    [Fact]
    public async Task Cancelling_stops_the_run_without_refreshing()
    {
        var first = await StoreAsync("first");
        var second = await StoreAsync("second");
        _adapter.Metadata[first] = new ModMetadata([new("kind", "map")], []);
        _adapter.Metadata[second] = new ModMetadata([new("kind", "map")], []);
        _mods.Add(_repoA, Version("a_mod", first, revision: 0));
        _mods.Add(_repoA, Version("b_mod", second, revision: 0));

        var items = await _backfill.PlanAsync([Repo(_repoA)], CancellationToken.None);

        using var cancel = new CancellationTokenSource();
        _server.OnWrite = cancel.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _backfill.RunAsync(items, new SyncProgress<ModMetadataBackfillProgress>(_ => { }), cancel.Token));
        Assert.Empty(_mods.Refreshed);
    }


    private ModMetadataBackfillRepo Repo(Guid id, RepoMembershipLevel level = RepoMembershipLevel.Member)
        => new(id, "Repo", level, _adapter);

    private static ModDto Version(string modId, string hash, int revision)
        => new() { ModId = modId, VersionId = "1.0", DisplayName = modId, ContentHash = hash, MetadataRevision = revision };

    private async Task<string> StoreAsync(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Hash(content);

        await _store.IngestAsync(new MemoryStream(bytes), hash, null, CancellationToken.None);

        return hash;
    }

    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));


    /// <summary>Reports on the calling thread, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        private readonly Lock _lock = new();

        public void Report(T value)
        {
            lock (_lock)
            {
                report(value);
            }
        }
    }

    /// <summary>Reads metadata by the file's name, which in a content store is its hash.</summary>
    private sealed class FakeMetadataAdapter : IBaseModAdapter
    {
        public ConcurrentDictionary<string, ModMetadata> Metadata { get; } = [];
        public ConcurrentDictionary<string, Exception> Failures { get; } = [];

        public int MetadataRevision => 1;

        public SavegameCompatibilityPolicy SavegameCompatibility { get; } = new(1, 1, 5, 50);

        public Task<ModMetadata?> ReadMetadataAsync(string path, CancellationToken cancellationToken)
        {
            var hash = Path.GetFileName(path);

            return Failures.TryGetValue(hash, out var failure)
                ? Task.FromException<ModMetadata?>(failure)
                : Task.FromResult(Metadata.GetValueOrDefault(hash));
        }

        public Task<IEnumerable<LocalMod>> GetModsFromFolder(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<LocalMod?> ReadModFileAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ILocalModAdapter WithLocalSettings(string serializedLocalSettings) => throw new NotSupportedException();
        public ILocalModAdapter WithLocalSettings(DynamicForm localSettings) => throw new NotSupportedException();
    }

    private sealed class FakeModStore : IModStore
    {
        private readonly Dictionary<Guid, List<ModDto>> _versions = [];

        public List<Guid> Refreshed { get; } = [];

        public void Add(Guid repoId, ModDto version)
        {
            if (!_versions.TryGetValue(repoId, out var versions))
            {
                _versions[repoId] = versions = [];
            }

            versions.Add(version);
        }

        public Task<IReadOnlyList<ModDto>> GetAsync(Guid repoId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ModDto>>([.. _versions.GetValueOrDefault(repoId, []).OrderBy(x => x.ModId, StringComparer.Ordinal).ThenBy(x => x.VersionId, StringComparer.Ordinal)]);

        public Task RefreshAsync(Guid repoId, CancellationToken cancellationToken)
        {
            Refreshed.Add(repoId);

            return Task.CompletedTask;
        }

        public bool IsLoaded(Guid repoId) => _versions.ContainsKey(repoId);

        public void ClearUserState() => _versions.Clear();
    }

    private sealed class FakeMetadataClient : IModsClient
    {
        private readonly HashSet<string> _refused = [];

        public ConcurrentQueue<(Guid RepoId, string ModId, string VersionId, ModMetadataDto Request)> Writes { get; } = [];

        public Exception? Failure { get; set; }

        public Action? OnWrite { get; set; }

        public void Refuse(string modId) => _refused.Add(modId);

        public Task<ModDto> SetModVersionMetadataV1Async(Guid repoId, string modId, string versionId, ModMetadataDto request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Failure is not null)
            {
                throw Failure;
            }

            if (_refused.Contains(modId))
            {
                throw new ApiException<CustomProblemDetails>(
                    "Refused", 400, null, new Dictionary<string, IEnumerable<string>>(), new CustomProblemDetails { Type = ProblemType.InvalidModAttributes }, null);
            }

            Writes.Enqueue((repoId, modId, versionId, request));
            OnWrite?.Invoke();

            return Task.FromResult(new ModDto { ModId = modId, VersionId = versionId, MetadataRevision = request.Revision });
        }

        public Task<GetModsResponse> GetModsV1Async(Guid repoId, long? after = null, int? limit = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModDto> RegisterModV1Async(Guid repoId, RegisterModRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GetModUsageResponse> GetModUsageV1Async(Guid repoId, string? cursor = null, int? limit = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteModV1Async(Guid repoId, string modId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetModsHiddenV1Async(Guid repoId, SetModsHiddenRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModPinsDto> GetModPinsV1Async(Guid repoId, string modId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GetModVersionsResponse> GetModVersionsV1Async(Guid repoId, string modId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteModVersionV1Async(Guid repoId, string modId, string versionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModPinsDto> GetModVersionPinsV1Async(Guid repoId, string modId, string versionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModDto> SetModVersionImagesV1Async(Guid repoId, string modId, string versionId, SetModVersionImagesRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MoveModVersionResponse> MoveModVersionV1Async(Guid repoId, string modId, string versionId, MoveModVersionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
