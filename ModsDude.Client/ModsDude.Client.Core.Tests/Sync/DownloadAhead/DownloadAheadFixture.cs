using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Connectivity;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Persistence;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Sync.DownloadAhead;
using ModsDude.Client.Core.Tests.Disks;
using ModsDude.Client.Core.Transfers;

namespace ModsDude.Client.Core.Tests.Sync.DownloadAhead;

/// <summary>
/// One game following one profile, applied at revision 1, with a store and a server whose pins differ
/// per revision. Time is fake: <see cref="SettleAsync"/> moves it on until a condition holds.
/// </summary>
internal sealed class DownloadAheadFixture : IDisposable
{
    private readonly TempDirectory _root = new("download-ahead");


    public DownloadAheadFixture(long storeLimit = 1L << 30)
    {
        Store = new ContentStore("C:\\", _root.CreateSubdirectory("store"), storeLimit);
        Manifests = new SyncManifestStore(_root.CreateSubdirectory("manifests"));
        _root.CreateSubdirectory("mods");
        Downloader = new HoldingDownloader(Server);

        var provider = new FakeStoreProvider(Store);
        var folders = new FakeModFolders(new GameModFolder(Target, ModFolder));

        Pins = new StorePins(folders, provider, Manifests, NullLogger<StorePins>.Instance);
        Facts.Active = new ActiveProfile(Server.RepoId, Server.ProfileId);
        Facts.Folder = ModFolder;
        Maintenance = new FakeContentStoreMaintenance((_, _) => Task.FromResult(0L));

        Service = new DownloadAheadService(
            Facts,
            Manifests,
            Server,
            Server,
            Downloader,
            new FakeStoreIntegrity(),
            Gate,
            provider,
            Pins,
            Maintenance,
            Leases,
            DiskSpace,
            Settings,
            Connection,
            Network,
            new TestSessionWork(),
            Time,
            NullLogger<DownloadAheadService>.Instance);

        Apply(revision: 1);
    }


    public static ModTargetRef Target { get; } = Keys.Target();

    public string ModFolder => _root.Combine("mods");
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    public RevisionServer Server { get; } = new();
    public HoldingDownloader Downloader { get; }
    public ContentStore Store { get; }
    public SyncManifestStore Manifests { get; }
    public StorePins Pins { get; }
    public FakeContentStoreMaintenance Maintenance { get; }
    public ResourceLeases Leases { get; } = new();
    public ContentFetchGate Gate { get; } = new();
    public FakeDiskSpace DiskSpace { get; } = new();
    public FakeFacts Facts { get; } = new();
    public string Link(string modId, string content) => $"{modId}/{content}";
    public FakeSettings Settings { get; } = new();
    public FakeConnection Connection { get; } = new();
    public FakeNetwork Network { get; } = new();
    public DownloadAheadService Service { get; }


    /// <summary>What the folder's manifest says was last applied.</summary>
    public void Apply(int revision)
    {
        Manifests.Write(new SyncManifest
        {
            Target = Target,
            RepoId = Server.RepoId,
            ProfileId = Server.ProfileId,
            ProfileRevision = revision,
            SyncedAt = Time.GetUtcNow(),
            ModFolder = ModFolder,
            Entries = []
        });

        Facts.Raise();
    }

    /// <summary>A file in the mod folder that no apply put there, as an in-game install leaves one.</summary>
    public string PutInFolder(string modId, string content) => _root.WriteFile(Path.Combine("mods", $"{modId}.zip"), content);

    /// <summary>The profile gets a new head, as the change poll would report it.</summary>
    public void MoveHead(int revision)
    {
        Facts.Head = revision;
        Facts.Raise();
    }

    public bool Holds(string content) => Store.Contains(SyncTestContent.HashOf(content));

    public IReadOnlySet<string> Reserved => Pins.GetReserved(Store);

    /// <summary>Moves fake time on, a debounce at a time, until <paramref name="condition"/> holds.</summary>
    public async Task SettleAsync(Func<bool> condition, TimeSpan? step = null)
    {
        for (var i = 0; i < 300; i++)
        {
            if (condition())
            {
                return;
            }

            Time.Advance(step ?? TimeSpan.FromSeconds(2));
            await Task.Delay(10);
        }

        Assert.Fail("The condition never held.");
    }

    public void Dispose()
    {
        Service.Dispose();
        _root.Dispose();
    }
}


/// <summary>A profile whose pins are set per revision, and the bytes behind them.</summary>
internal sealed class RevisionServer : IProfileModPinsClient, IFilesClient
{
    private readonly FakeSyncServer _files = new();
    private readonly Dictionary<int, List<ProfileModPinDto>> _revisions = [];


    public Guid RepoId => _files.RepoId;
    public Guid ProfileId => _files.ProfileId;


    public void Pin(int revision, string modId, string content)
    {
        _files.Register(modId, content, content);

        if (_revisions.TryGetValue(revision, out var pins) is false)
        {
            _revisions[revision] = pins = [];
        }

        pins.Add(new ProfileModPinDto
        {
            ModId = modId,
            ModVersionId = content,
            FileName = $"{modId}.zip",
            ContentHash = SyncTestContent.HashOf(content),
            SizeBytes = SyncTestContent.Bytes(content).Length
        });
    }

    public void LoseFile(string modId) => _files.LoseFile(modId);

    public byte[] Blob(string link) => _files.Blob(link);

    public Task<GetProfileModPinsResponse> GetProfileModPinsV1Async(Guid repoId, Guid profileId, int? revision = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new GetProfileModPinsResponse
        {
            Revision = revision ?? _revisions.Keys.Max(),
            IsHead = true,
            Pins = [.. _revisions.GetValueOrDefault(revision ?? _revisions.Keys.Max()) ?? []]
        });

    public Task<CreateModDownloadLinkResponse> CreateModDownloadLinkV1Async(CreateModDownloadLinkRequest request, CancellationToken cancellationToken = default)
        => _files.CreateModDownloadLinkV1Async(request, cancellationToken);

    public Task<CreateModUploadLinkResponse> CreateModUploadLinkV1Async(CreateModUploadLinkRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<CreateSavegameDownloadLinkResponse> CreateSavegameDownloadLinkV1Async(CreateSavegameDownloadLinkRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<CreateSavegameUploadLinkResponse> CreateSavegameUploadLinkV1Async(CreateSavegameUploadLinkRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}


/// <summary>Serves the server's bytes, and keeps a download open for as long as a test holds its link.</summary>
internal sealed class HoldingDownloader(RevisionServer server) : IModFileDownloader
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TaskCompletionSource> _held = [];
    private readonly List<(string Link, bool Background)> _opened = [];
    private readonly HashSet<string> _failNext = [];


    public IReadOnlyList<(string Link, bool Background)> Opened
    {
        get
        {
            lock (_lock)
            {
                return [.. _opened];
            }
        }
    }

    public int OpenedCount(string link) => Opened.Count(x => x.Link == link);

    public void Hold(string link)
    {
        lock (_lock)
        {
            _held[link] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>The next download of <paramref name="link"/> fails, as a dropped connection does.</summary>
    public void FailNext(string link)
    {
        lock (_lock)
        {
            _failNext.Add(link);
        }
    }

    public void Release(string link)
    {
        lock (_lock)
        {
            if (_held.Remove(link, out var held))
            {
                held.SetResult();
            }
        }
    }

    public async Task<ModFileDownload> OpenAsync(string link, IProgress<long>? bytesReceived, TransferPriority priority, CancellationToken cancellationToken)
    {
        Task? held;

        lock (_lock)
        {
            _opened.Add((link, priority.IsBackground));
            held = _held.GetValueOrDefault(link)?.Task;

            if (_failNext.Remove(link))
            {
                throw new HttpRequestException("The connection dropped.");
            }
        }

        if (held is not null)
        {
            await held.WaitAsync(cancellationToken);
        }

        var bytes = server.Blob(link);

        return new ModFileDownload(new MemoryStream(bytes), bytes.Length, new MemoryStream());
    }
}


internal sealed class FakeFacts : IDownloadAheadFacts
{
    public event EventHandler? Changed;

    public int? Head { get; set; } = 1;
    public int? Required { get; set; }
    public ActiveProfile? Active { get; set; }
    public string Folder { get; set; } = "";

    public void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    public IReadOnlyList<DriftCandidate> GetCandidates()
        => [new DriftCandidate(Keys.Game(), "Farming Simulator 25", [new GameModFolder(DownloadAheadFixture.Target, Folder)], Active)];

    public int? GetRequiredRevision(GameIdentity game, Guid profileId) => Required;

    public int? GetHeadRevision(ActiveProfile profile) => Head;

    public string? GetProfileName(Guid repoId, Guid profileId) => "Season 4";

    public bool IsRepoGone(Guid repoId) => false;
}

internal sealed class FakeSettings : IClientSettingsRepository
{
    private readonly ClientSettings _settings = new();

    public event EventHandler? Changed;

    public T Read<T>(Func<ClientSettings, T> read) => read(_settings);

    public ClientSettings Snapshot() => throw new NotSupportedException();

    public void Update(Action<ClientSettings> update)
    {
        update(_settings);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}


internal sealed class FakeConnection : IServerConnection
{
    private bool _online = true;

    public event EventHandler? Changed;

    public bool IsOnline => _online;

    public void ReportReachable() => Set(true);

    public void ReportUnreachable() => Set(false);

    private void Set(bool online)
    {
        _online = online;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}


internal sealed class FakeNetwork : INetworkCostMonitor
{
    private bool _metered;

    public event EventHandler? Changed;

    public bool IsMetered
    {
        get => _metered;
        set
        {
            _metered = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
