using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Connectivity;
using ModsDude.Client.Core.Disks;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Sessions;
using System.Threading.Channels;

namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <inheritdoc cref="IDownloadAheadService"/>
/// <remarks>
/// <para>
/// <b>Reconciles towards the targets, blob by blob.</b> Every change it hears of wakes one loop, which
/// works out what the stores should hold and diffs it against what is downloading: a blob no longer
/// wanted is cancelled, a new one started, and one still wanted keeps going. So a revision that moves
/// mid-download keeps the files both revisions share. Blobs of a revision left behind stay in the store
/// as ordinary least-recently-used entries.
/// </para>
/// <para>
/// <b>Never in the way.</b> Each blob holds a yieldable shared lease on the stores, so store maintenance
/// never waits for it; it gives way and starts that blob again afterwards. An apply that needs a blob
/// being downloaded joins the download through <see cref="IContentFetchGate"/>, at full speed from then on.
/// </para>
/// <para>
/// <b>Never over the store's limit.</b> What it needs in a store, plus what a sweep can't drop, must fit
/// inside the limit, and the disk must keep room to spare (<see cref="DownloadAheadPlanner"/>); otherwise
/// that store is skipped and the apply downloads as usual. What it plans to use is reserved through
/// <see cref="IStorePins"/>, so no sweep drops it first.
/// </para>
/// </remarks>
public sealed class DownloadAheadService : IDownloadAheadService
{
    /// <summary>Changes arrive in bursts: a poll that moves three stores, an apply that writes three manifests.</summary>
    private static readonly TimeSpan _debounce = TimeSpan.FromSeconds(2);

    private const int _concurrentFetches = 2;

    private readonly IDownloadAheadFacts _facts;
    private readonly IContentStoreProvider _storeProvider;
    private readonly IStorePins _storePins;
    private readonly IContentStoreMaintenance _maintenance;
    private readonly IResourceLeases _leases;
    private readonly IClientSettingsRepository _settings;
    private readonly IServerConnection _connection;
    private readonly INetworkCostMonitor _network;
    private readonly ISessionWork _session;
    private readonly TimeProvider _time;
    private readonly ILogger<DownloadAheadService> _logger;
    private readonly ModFetcher _fetcher;
    private readonly DownloadAheadPlanner _planner;

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _fetchSlots = new(_concurrentFetches);
    private readonly Lock _lock = new();

    // Everything below is guarded by _lock.
    private readonly Dictionary<(string, string), Running> _running = [];
    private readonly Dictionary<(string, string), Failure> _failed = [];
    private readonly Dictionary<DownloadAheadKey, DownloadAheadTally> _tallies = [];
    private readonly HashSet<(DownloadAheadKey, string)> _notFound = [];
    private readonly HashSet<DownloadAheadKey> _heldBack = [];
    private bool _sweepOwed;

    private ITimer? _retryTimer;
    private DateTimeOffset? _retryAt;
    private Task? _loop;


    public DownloadAheadService(
        IDownloadAheadFacts facts,
        ISyncManifestStore manifestStore,
        IProfileModPinsClient pinsClient,
        IFilesClient filesClient,
        IModFileDownloader downloader,
        IStoreIntegrityService storeIntegrity,
        IContentFetchGate fetchGate,
        IContentStoreProvider storeProvider,
        IStorePins storePins,
        IContentStoreMaintenance maintenance,
        IResourceLeases leases,
        IDiskSpace diskSpace,
        IClientSettingsRepository settings,
        IServerConnection connection,
        INetworkCostMonitor network,
        ISessionWork session,
        TimeProvider time,
        ILogger<DownloadAheadService> logger)
    {
        _facts = facts;
        _storeProvider = storeProvider;
        _storePins = storePins;
        _maintenance = maintenance;
        _leases = leases;
        _settings = settings;
        _connection = connection;
        _network = network;
        _session = session;
        _time = time;
        _logger = logger;
        _fetcher = new ModFetcher(filesClient, downloader, storeIntegrity, fetchGate, logger);
        _planner = new DownloadAheadPlanner(facts, manifestStore, pinsClient, storeProvider, storePins, diskSpace, time, logger);
    }


    public event EventHandler? Changed;


    public IReadOnlyList<DownloadAheadProgress> Progress
    {
        get
        {
            lock (_lock)
            {
                return [.. _tallies
                    .Select(x => x.Value.Describe(x.Key, _running))
                    .OfType<DownloadAheadProgress>()
                    .OrderBy(x => x.ProfileName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(x => x.Key.ProfileId)];
            }
        }
    }

    public int FailedFiles
    {
        get
        {
            lock (_lock)
            {
                return _failed.Count;
            }
        }
    }


    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _facts.Changed += OnChanged;
        _connection.Changed += OnChanged;
        _network.Changed += OnChanged;
        _settings.Changed += OnChanged;

        _loop = RunAsync(_lifetime.Token);
        Wake();
    }

    public void HoldBack(DownloadAheadKey key)
    {
        lock (_lock)
        {
            _heldBack.Add(key);
        }

        Wake();
    }

    public void ClearUserState()
    {
        lock (_lock)
        {
            CancelAll();
            _failed.Clear();
            _tallies.Clear();
            _notFound.Clear();
            _heldBack.Clear();
        }

        _planner.Clear();
        _storePins.Reserve(new Dictionary<string, IReadOnlySet<string>>());
        Publish();
        Wake();
    }

    public void Dispose()
    {
        _facts.Changed -= OnChanged;
        _connection.Changed -= OnChanged;
        _network.Changed -= OnChanged;
        _settings.Changed -= OnChanged;

        _lifetime.Cancel();

        lock (_lock)
        {
            CancelAll();
            _retryTimer?.Dispose();
        }
    }


    private void OnChanged(object? sender, EventArgs e) => Wake();

    private void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>The one loop. Never faults: a failed pass is logged, and the next change or retry runs another.</summary>
    private async Task RunAsync(CancellationToken lifetime)
    {
        try
        {
            while (await _wake.Reader.WaitToReadAsync(lifetime))
            {
                _wake.Reader.TryRead(out _);

                await Task.Delay(_debounce, _time, lifetime);

                _wake.Reader.TryRead(out _);

                try
                {
                    await ReconcileAsync(lifetime);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // The session is stopping. The next session wakes the loop again.
                    _logger.LogDebug("Downloading ahead stopped with the session.");
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Working out what to download ahead failed.");
                    ArmRetry(_time.GetUtcNow() + Failure.Delay(1));
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Disposed.
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Downloading ahead stopped unexpectedly.");
        }
    }

    private async Task ReconcileAsync(CancellationToken lifetime)
    {
        var session = _session.Stopping;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session);
        var cancellationToken = stop.Token;

        var enabled = _settings.Read(x => x.DownloadAhead.Enabled);
        var canDownload = enabled && _connection.IsOnline && _network.IsMetered is false;

        var plan = canDownload
            ? await PlanAsync(cancellationToken)
            : DownloadAheadPlan.Empty;

        // Offline or metered, what is already stored stays reserved for the apply; turned off, nothing is.
        if (canDownload || enabled is false)
        {
            _storePins.Reserve(plan.Reserved);
        }

        bool sweep;
        IReadOnlyList<Running> started;

        lock (_lock)
        {
            started = Apply(plan, lifetime, session);
            sweep = _sweepOwed && _running.Count == 0;

            if (sweep)
            {
                _sweepOwed = false;
            }
        }

        // Outside the lock, since a blob that ends at once takes it again.
        foreach (var running in started)
        {
            running.Task = RunItemAsync(running);
        }

        Publish();

        if (sweep)
        {
            // Blobs of a revision left behind, now that nothing is downloading. Reserved ones stay.
            await _maintenance.SweepAllAsync(cancellationToken);
        }
    }

    private async Task<DownloadAheadPlan> PlanAsync(CancellationToken cancellationToken)
    {
        var targets = _planner.FindTargets();
        var keys = targets.Select(x => x.Key).ToHashSet();
        HashSet<(DownloadAheadKey, string)> notFound;
        HashSet<(string, string)> running;

        lock (_lock)
        {
            // A key that is no longer a target is forgotten, so coming back to it starts afresh.
            _heldBack.IntersectWith(keys);
            _notFound.RemoveWhere(x => keys.Contains(x.Item1) is false);

            targets = [.. targets.Where(x => _heldBack.Contains(x.Key) is false)];
            notFound = [.. _notFound];
            running = [.. _running.Keys];
        }

        var (plan, readFailed) = await _planner.PlanAsync(targets, notFound, running, cancellationToken);

        if (readFailed)
        {
            ArmRetry(_time.GetUtcNow() + Failure.Delay(1));
        }

        return plan;
    }

    /// <summary>
    /// Cancels what the plan no longer wants, and records what it wants that isn't running. Under the lock.
    /// </summary>
    /// <returns>The blobs to start, once the lock is released.</returns>
    private List<Running> Apply(DownloadAheadPlan plan, CancellationToken lifetime, CancellationToken session)
    {
        var wanted = plan.Items.ToDictionary(x => x.Id);

        foreach (var (id, running) in _running.Where(x => wanted.ContainsKey(x.Key) is false).ToList())
        {
            running.Cancellation.Cancel();
            _running.Remove(id);
        }

        foreach (var id in _failed.Keys.Where(x => wanted.ContainsKey(x) is false).ToList())
        {
            _failed.Remove(id);
        }

        var keys = plan.Items.SelectMany(x => x.Keys).ToHashSet();

        foreach (var key in _tallies.Keys.Where(x => keys.Contains(x) is false).ToList())
        {
            _tallies.Remove(key);
        }

        var now = _time.GetUtcNow();
        var started = new List<Running>();

        foreach (var item in plan.Items)
        {
            if (_running.ContainsKey(item.Id) || (_failed.TryGetValue(item.Id, out var failure) && failure.RetryAt > now))
            {
                continue;
            }

            foreach (var key in item.Keys)
            {
                if (_tallies.TryGetValue(key, out var tally) is false)
                {
                    _tallies[key] = tally = new DownloadAheadTally(_facts.GetProfileName(key.RepoId, key.ProfileId) ?? "a profile");
                }

                tally.Add(item);
            }

            var running = new Running(item, CancellationTokenSource.CreateLinkedTokenSource(lifetime, session));

            _running[item.Id] = running;
            started.Add(running);
        }

        if (_failed.Count > 0)
        {
            ArmRetry(_failed.Values.Min(x => x.RetryAt));
        }

        return started;
    }

    /// <summary>One blob, start to end. Never throws: every outcome lands in the state.</summary>
    private async Task RunItemAsync(Running running)
    {
        var item = running.Item;
        var cancellationToken = running.Cancellation.Token;
        var succeeded = false;

        try
        {
            await _fetchSlots.WaitAsync(cancellationToken);

            try
            {
                await FetchYieldingAsync(running, cancellationToken);
                succeeded = true;
            }
            finally
            {
                _fetchSlots.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // No longer wanted, held back, or the session is ending.
        }
        catch (Exception exception) when (exception is ApiException<CustomProblemDetails> { Result.Type: ProblemType.FileNotFound })
        {
            _logger.LogInformation("Not downloading {Mod} ahead: the server doesn't have it.", item.Fetch.DisplayName);

            lock (_lock)
            {
                foreach (var key in item.Keys)
                {
                    _notFound.Add((key, item.Id.Hash));
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Downloading {Mod} {Version} ahead into {Store} failed.",
                item.Fetch.ModId.Value, item.Fetch.VersionId.Value, item.Store.RootPath);

            lock (_lock)
            {
                var attempts = (_failed.GetValueOrDefault(item.Id)?.Attempts ?? 0) + 1;
                _failed[item.Id] = new Failure(attempts, _time.GetUtcNow() + Failure.Delay(attempts));
            }
        }
        finally
        {
            lock (_lock)
            {
                if (_running.TryGetValue(item.Id, out var current) && current == running)
                {
                    _running.Remove(item.Id);
                }

                if (succeeded)
                {
                    _failed.Remove(item.Id);
                    _sweepOwed = true;

                    foreach (var key in item.Keys)
                    {
                        _tallies.GetValueOrDefault(key)?.Finish(item);
                    }
                }
                else
                {
                    foreach (var key in item.Keys)
                    {
                        _tallies.GetValueOrDefault(key)?.Remove(item);
                    }
                }
            }

            running.Cancellation.Dispose();

            Publish();
            Wake();
        }
    }

    /// <summary>
    /// Fetches under a yieldable lease on the stores. When maintenance wants a store, the lease is let go,
    /// queued for again behind it, and the blob started over.
    /// </summary>
    private async Task FetchYieldingAsync(Running running, CancellationToken cancellationToken)
    {
        var item = running.Item;
        var allStores = _storeProvider.GetAllStores()
            .Append(item.Store)
            .DistinctBy(x => FileSystemHelper.NormalizePathForComparison(x.RootPath))
            .ToList();

        var progress = new Forwarder(x =>
        {
            lock (_lock)
            {
                running.Transferred = x.Transferred;
            }

            Publish();
        });

        while (true)
        {
            using var yielded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            void GiveWay()
            {
                try
                {
                    yielded.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Maintenance asked just as this blob let go of the lease; there is nothing left to give up.
                    _logger.LogDebug("Downloading {Mod} ahead had already let go when asked to give way.", item.Fetch.DisplayName);
                }
            }

            try
            {
                using var lease = await _leases.AcquireYieldableSharedAsync(
                    allStores.Select(ResourceKeys.Store), "Downloading ahead", GiveWay, yielded.Token);

                await _fetcher.FetchOneAsync(item.RepoId, item.Store, allStores, item.Fetch, background: true, progress, yielded.Token);

                return;
            }
            catch (OperationCanceledException) when (yielded.IsCancellationRequested && cancellationToken.IsCancellationRequested is false)
            {
                _logger.LogDebug("Downloading {Mod} ahead gave way to store maintenance.", item.Fetch.DisplayName);
            }
        }
    }

    /// <summary>Under the lock.</summary>
    private void CancelAll()
    {
        foreach (var running in _running.Values)
        {
            running.Cancellation.Cancel();
        }

        _running.Clear();
    }

    /// <summary>Wakes the loop at <paramref name="at"/>, unless it is already due to wake sooner.</summary>
    private void ArmRetry(DateTimeOffset at)
    {
        var now = _time.GetUtcNow();

        lock (_lock)
        {
            if (_retryAt is DateTimeOffset armed && armed > now && armed <= at)
            {
                return;
            }

            _retryAt = at;
            _retryTimer?.Dispose();
            _retryTimer = _time.CreateTimer(_ => Wake(), null, at > now ? at - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private void Publish()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A listener to downloading ahead failed.");
        }
    }


    /// <summary>A blob being downloaded, or waiting for a slot. <see cref="Transferred"/> is guarded by the service's lock.</summary>
    internal sealed class Running(DownloadAheadItem item, CancellationTokenSource cancellation)
    {
        public DownloadAheadItem Item { get; } = item;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public long Transferred { get; set; }

        /// <summary>The blob's run, which never throws; held so it has an owner.</summary>
        public Task? Task { get; set; }
    }

    private sealed record Failure(int Attempts, DateTimeOffset RetryAt)
    {
        public static TimeSpan Delay(int attempts) => attempts switch
        {
            1 => TimeSpan.FromMinutes(1),
            2 => TimeSpan.FromMinutes(5),
            _ => TimeSpan.FromMinutes(15)
        };
    }

    private sealed class Forwarder(Action<FetchedBytes> report) : IProgress<FetchedBytes>
    {
        public void Report(FetchedBytes value) => report(value);
    }
}
