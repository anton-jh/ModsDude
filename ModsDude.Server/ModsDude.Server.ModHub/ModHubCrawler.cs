using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Domain.ModHub;
using ModsDude.Server.Persistence;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.ModHub;

/// <summary>
/// Keeps <see cref="ModHubMod"/> in step with ModHub, so a client can ask what ModHub has without asking
/// ModHub. A run does up to three things per game, in this order:
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Sweep</b>: read every page of the "latest" listing and fetch each mod not yet stored. The first
/// one is the backfill. Due every <see cref="ModHubCrawlSettings.SweepInterval"/>, and resumable: the next
/// page is saved after each one.</item>
/// <item><b>Poll</b>: read the top of the listing down to where the previous poll left off, and fetch
/// everything above that; see <see cref="ModHubListingChanges"/>.</item>
/// <item><b>Refresh</b>: read again the mods read longest ago. This catches what the listing's order cannot
/// show, and it is how a mod ModHub removed gets deleted.</item>
/// </list>
/// <para>
/// A run holds a session advisory lock, so two runs never interleave. A run that finds it taken does nothing.
/// </para>
/// <para>
/// A game whose run meets a page it cannot read stops, keeping what it already saved: a redesigned site has
/// to show up as an error in the log, never as every mod gone.
/// </para>
/// </remarks>
public class ModHubCrawler(
    ApplicationDbContext dbContext,
    IModHubSite site,
    TimeProvider time,
    ILogger<ModHubCrawler> logger)
    : IModHubCrawler
{
    /// <summary>
    /// How many mod pages in a row may fail to parse before the run is taken to be reading a site that has
    /// changed, rather than one odd mod.
    /// </summary>
    public const int UnreadableModsInARow = 5;


    public async Task<ModHubCrawlOutcome> CrawlAsync(ModHubCrawlSettings settings, CancellationToken cancellationToken)
    {
        await using var runLock = await TryLockAsync(cancellationToken);

        if (runLock is null)
        {
            logger.LogInformation("Another ModHub crawl is in progress; this one does nothing.");
            return new ModHubCrawlOutcome(true, []);
        }

        var results = new List<ModHubGameCrawl>();

        foreach (var game in settings.Games.Distinct())
        {
            results.Add(new ModHubGameCrawl(game, await CrawlGuardedAsync(game, settings, cancellationToken)));
        }

        return new ModHubCrawlOutcome(false, results);
    }


    private async Task<ModHubGameCrawlResult> CrawlGuardedAsync(string game, ModHubCrawlSettings settings, CancellationToken cancellationToken)
    {
        // A game that failed may have left entities behind that its last save never took.
        dbContext.ChangeTracker.Clear();

        try
        {
            await CrawlGameAsync(game, settings, cancellationToken);
            return ModHubGameCrawlResult.Crawled;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ModHubUnavailableException exception)
        {
            logger.LogWarning(exception, "ModHub was unavailable while crawling {Game}; trying again next run.", game);
            return ModHubGameCrawlResult.Unavailable;
        }
        catch (ModHubUnreadableException exception)
        {
            // The one to notice: nothing will be picked up until the parser is brought up to date.
            logger.LogError(exception, "A ModHub page for {Game} could not be read. ModHub may have changed its pages.", game);
            return ModHubGameCrawlResult.Unreadable;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Crawling ModHub for {Game} failed.", game);
            return ModHubGameCrawlResult.Failed;
        }
    }

    private async Task CrawlGameAsync(string game, ModHubCrawlSettings settings, CancellationToken cancellationToken)
    {
        var state = await dbContext.ModHubCrawlStates.FindAsync([game], cancellationToken);

        if (state is null)
        {
            state = new ModHubCrawlState { Game = game };
            dbContext.ModHubCrawlStates.Add(state);
        }

        var run = new GameRun(game, state);

        if (state.IsSweepDue(time.GetUtcNow().UtcDateTime, settings.SweepInterval))
        {
            await SweepAsync(run, cancellationToken);
        }

        await PollAsync(run, settings.PollPageLimit, cancellationToken);
        await RefreshAsync(run, settings.RefreshPerPoll, cancellationToken);
    }

    private async Task SweepAsync(GameRun run, CancellationToken cancellationToken)
    {
        var fetched = 0;

        if (run.State.SweepPage == 0)
        {
            logger.LogInformation("Starting a sweep of ModHub's {Game} listing.", run.Game);
        }

        while (true)
        {
            var listingPage = await ReadListingPageAsync(run.Game, run.State.SweepPage, cancellationToken);

            if (listingPage.IsPastEnd)
            {
                var pages = run.State.SweepPage;

                run.State.CompleteSweep(time.GetUtcNow().UtcDateTime);
                await SaveAsync(cancellationToken);

                logger.LogInformation(
                    "Swept ModHub's {Game} listing: {Pages} pages, {Fetched} mods fetched this run.",
                    run.Game, pages, fetched);

                return;
            }

            var ids = listingPage.ModIds;
            var known = await dbContext.ModHubMods.GetKnownIdsAsync(run.Game, ids, cancellationToken);

            foreach (var id in ids.Where(x => known.Contains(x) is false).Distinct())
            {
                await FetchAsync(run, id, cancellationToken);
                fetched++;
            }

            run.State.RecordSweptPage(ids);
            await SaveAsync(cancellationToken);
        }
    }

    private async Task PollAsync(GameRun run, int pageLimit, CancellationToken cancellationToken)
    {
        var listing = new List<int>();
        List<int>? firstPage = null;
        int? boundary = null;

        for (var page = 0; page < pageLimit; page++)
        {
            var listingPage = await ReadListingPageAsync(run.Game, page, cancellationToken);

            firstPage ??= [.. listingPage.ModIds];
            listing.AddRange(listingPage.ModIds);
            boundary = ModHubListingChanges.FindBoundary(listing, run.State.HeadModIds);

            if (boundary is not null || listingPage.IsPastEnd)
            {
                break;
            }
        }

        if (boundary is null)
        {
            logger.LogInformation(
                "A ModHub poll of {Game} did not find where the previous one ended; taking all {Count} mods it read as changed.",
                run.Game, listing.Count);
        }

        var changed = listing.Take(boundary ?? listing.Count).Distinct().ToList();

        foreach (var id in changed)
        {
            await FetchAsync(run, id, cancellationToken);
        }

        run.State.RecordPoll(firstPage ?? [], time.GetUtcNow().UtcDateTime);
        await SaveAsync(cancellationToken);

        if (changed.Count > 0)
        {
            logger.LogInformation("A ModHub poll of {Game} found {Count} new or updated mods.", run.Game, changed.Count);
        }
    }

    private async Task RefreshAsync(GameRun run, int count, CancellationToken cancellationToken)
    {
        var stalest = await dbContext.ModHubMods.GetStalestIdsAsync(run.Game, count, cancellationToken);

        foreach (var id in stalest)
        {
            await FetchAsync(run, id, cancellationToken);
        }

        await SaveAsync(cancellationToken);
    }

    /// <summary>
    /// A listing page, where the first page being empty is taken to be a site that has changed rather than
    /// a listing with nothing in it: ModHub always has mods.
    /// </summary>
    private async Task<ModHubListingPage> ReadListingPageAsync(string game, int page, CancellationToken cancellationToken)
    {
        var listingPage = await site.GetLatestPage(game, page, cancellationToken);

        return page == 0 && listingPage.IsPastEnd
            ? throw new ModHubUnreadableException($"The first page of the {game} listing has no mods on it.")
            : listingPage;
    }

    /// <summary>
    /// Reads one mod's page and stores what it says, or deletes the mod where ModHub no longer has it. Not
    /// saved here; the caller saves at its own checkpoints.
    /// </summary>
    private async Task FetchAsync(GameRun run, int modHubId, CancellationToken cancellationToken)
    {
        ModHubModDetails? details;

        try
        {
            details = await site.GetMod(run.Game, modHubId, cancellationToken);
            run.UnreadableInARow = 0;
        }
        catch (ModHubUnreadableException exception) when (++run.UnreadableInARow < UnreadableModsInARow)
        {
            logger.LogWarning(exception, "ModHub's page for {Game} mod {ModHubId} could not be read; skipping it.", run.Game, modHubId);
            return;
        }

        var stored = await dbContext.ModHubMods.FindAsync([run.Game, modHubId], cancellationToken);

        if (details is null)
        {
            if (stored is not null)
            {
                dbContext.ModHubMods.Remove(stored);
                logger.LogInformation("{Game} mod {ModHubId} ({FileName}) is no longer on ModHub.", run.Game, modHubId, stored.FileName);
            }

            return;
        }

        if (stored is null)
        {
            dbContext.ModHubMods.Add(ModHubMod.Create(run.Game, modHubId, details, time.GetUtcNow().UtcDateTime));
        }
        else
        {
            stored.Apply(details, time.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>
    /// Saves, then lets go of the mods saved: a backfill would otherwise hold thousands of them in the
    /// change tracker and check every one on every save.
    /// </summary>
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken);

        foreach (var entry in dbContext.ChangeTracker.Entries<ModHubMod>().ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <returns>The held lock, or null where another run holds it.</returns>
    private async Task<RunLock?> TryLockAsync(CancellationToken cancellationToken)
    {
        // Session level, so the connection stays open for the whole run.
        await dbContext.Database.OpenConnectionAsync(cancellationToken);

        var acquired = await dbContext.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_lock({AdvisoryLockSpaces.ModHubCrawl}, 0) AS \"Value\"")
            .SingleAsync(cancellationToken);

        if (acquired)
        {
            return new RunLock(dbContext);
        }

        await dbContext.Database.CloseConnectionAsync();
        return null;
    }


    private sealed class GameRun(string game, ModHubCrawlState state)
    {
        public string Game { get; } = game;
        public ModHubCrawlState State { get; } = state;
        public int UnreadableInARow { get; set; }
    }

    private sealed class RunLock(ApplicationDbContext dbContext) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await dbContext.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({AdvisoryLockSpaces.ModHubCrawl}, 0)", CancellationToken.None);
            await dbContext.Database.CloseConnectionAsync();
        }
    }
}
