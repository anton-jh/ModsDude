using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Application.Services;
using ModsDude.Server.Domain.ModHub;
using ModsDude.Server.ModHub;
using Npgsql;

namespace ModsDude.Server.Persistence.Tests;

/// <remarks>Each test crawls a game code of its own and asserts only on it.</remarks>
[Collection(nameof(DatabaseCollection))]
public class ModHubCrawlerTests(DatabaseFixture fixture)
{
    private static readonly DateTime _start = new(2026, 6, 1, 17, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan _sweepInterval = TimeSpan.FromDays(7);

    private readonly string _game = $"t{Guid.NewGuid():N}";
    private readonly FakeModHubSite _site = new();
    private readonly Clock _clock = new() { Current = _start };


    [Fact]
    public async Task The_first_run_sweeps_every_page_and_takes_the_first_one_as_the_head()
    {
        _site.List([1, 2, 3], [], [4, 5]);

        var outcome = await CrawlAsync();

        Assert.Equal([new ModHubGameCrawl(_game, ModHubGameCrawlResult.Crawled)], outcome.Games);
        Assert.Equal([1, 2, 3, 4, 5], await StoredIdsAsync());

        var state = await StateAsync();
        Assert.Null(state.SweepNextPage);
        Assert.Equal(_start, state.SweepCompletedAt);
        Assert.Equal(_start, state.CurrentAsOf);
        Assert.Equal([1, 2, 3], state.HeadModIds);

        // The poll after the sweep finds the head the sweep took, so it fetches nothing again.
        Assert.Equal([1, 2, 3, 4, 5], _site.ModsRead);
    }

    [Fact]
    public async Task A_sweep_cancelled_partway_resumes_from_the_page_it_was_on()
    {
        _site.List([1, 2], [3, 4], [5, 6]);
        using var cancellation = new CancellationTokenSource();
        _site.OnModRead = id =>
        {
            if (id == 4)
            {
                cancellation.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CrawlAsync(cancellationToken: cancellation.Token));

        Assert.Equal(1, (await StateAsync()).SweepNextPage);
        Assert.Equal([1, 2], await StoredIdsAsync());

        _site.OnModRead = null;
        _site.ForgetRequests();
        var outcome = await CrawlAsync();

        Assert.False(outcome.WasBusy);
        Assert.Equal(1, _site.PagesRead[0]);
        Assert.DoesNotContain(1, _site.ModsRead);
        Assert.Equal([1, 2, 3, 4, 5, 6], await StoredIdsAsync());
        Assert.NotNull((await StateAsync()).SweepCompletedAt);
    }

    [Theory]
    [InlineData(true, ModHubGameCrawlResult.Unavailable)]
    [InlineData(false, ModHubGameCrawlResult.Failed)]
    public async Task A_sweep_that_fails_partway_keeps_its_progress_and_resumes(bool unavailable, ModHubGameCrawlResult expected)
    {
        _site.List([1, 2], [3, 4], [5, 6]);
        _site.FailingMods[4] = unavailable
            ? new ModHubUnavailableException("Down.")
            : new InvalidOperationException("Broken.");

        var outcome = await CrawlAsync();

        Assert.Equal([new ModHubGameCrawl(_game, expected)], outcome.Games);
        Assert.Equal(1, (await StateAsync()).SweepNextPage);
        Assert.Equal([1, 2], await StoredIdsAsync());

        _site.ForgetRequests();
        await CrawlAsync();

        Assert.Equal(1, _site.PagesRead[0]);
        Assert.Equal([1, 2, 3, 4, 5, 6], await StoredIdsAsync());
        Assert.NotNull((await StateAsync()).SweepCompletedAt);
    }

    [Fact]
    public async Task A_sweep_is_skipped_until_the_interval_has_passed()
    {
        _site.List([1, 2, 3], [4, 5, 6]);
        await CrawlAsync();

        _clock.Current = _start + _sweepInterval - TimeSpan.FromHours(1);
        _site.ForgetRequests();
        await CrawlAsync();

        Assert.Equal([0], _site.PagesRead);

        _clock.Current = _start + _sweepInterval;
        _site.ForgetRequests();
        await CrawlAsync();

        Assert.Equal([0, 1, 2, 0], _site.PagesRead);
        Assert.Equal(_clock.Current, (await StateAsync()).SweepCompletedAt);
    }

    [Fact]
    public async Task A_poll_fetches_what_changed_above_the_previous_head()
    {
        _site.List([1, 2, 3, 4], [5, 6, 7, 8], [9]);
        await CrawlAsync();

        // 100 is new; 3 was updated and lifted to the top.
        _site.List([100, 3, 1, 2], [4, 5, 6, 7], [8, 9]);
        _site.Versions[3] = "2.0";
        _clock.Current = _start.AddDays(1);
        _site.ForgetRequests();
        await CrawlAsync();

        Assert.Equal([100, 3], _site.ModsRead);
        Assert.Equal("2.0", (await StoredAsync(3)).Version);
        Assert.Contains(100, await StoredIdsAsync());

        var state = await StateAsync();
        Assert.Equal([100, 3, 1, 2], state.HeadModIds);
        Assert.Equal(_clock.Current, state.PolledAt);
    }

    [Fact]
    public async Task A_poll_that_does_not_find_the_previous_head_takes_everything_it_read_as_changed()
    {
        _site.List([1, 2], [3, 4]);
        await CrawlAsync();

        _site.List([11, 12], [13, 14], [15, 16], [1, 2], [3, 4]);
        _clock.Current = _start.AddDays(1);
        _site.ForgetRequests();
        await CrawlAsync(pollPageLimit: 2);

        Assert.Equal([0, 1], _site.PagesRead);
        Assert.Equal([11, 12, 13, 14], _site.ModsRead);
        Assert.Equal([11, 12], (await StateAsync()).HeadModIds);
    }

    [Fact]
    public async Task A_refresh_reads_again_the_mods_read_longest_ago()
    {
        _site.List([1, 2]);
        await CrawlAsync();

        _site.List([3, 4, 1, 2]);
        _clock.Current = _start.AddDays(1);
        await CrawlAsync();

        _clock.Current = _start.AddDays(2);
        _site.ForgetRequests();
        await CrawlAsync(refreshPerPoll: 2);

        Assert.Equal([1, 2], _site.ModsRead.Order());
        Assert.Equal(_clock.Current, (await StoredAsync(1)).FetchedAt);
        Assert.Equal(_start.AddDays(1), (await StoredAsync(3)).FetchedAt);
    }

    [Fact]
    public async Task A_mod_ModHub_no_longer_has_is_deleted()
    {
        _site.List([1, 2, 3]);
        await CrawlAsync();

        _site.List([1, 3]);
        _site.Versions.Remove(2);
        _clock.Current = _start.AddDays(1);
        await CrawlAsync(refreshPerPoll: 3);

        Assert.Equal([1, 3], await StoredIdsAsync());
    }

    [Fact]
    public async Task An_empty_first_page_changes_nothing()
    {
        _site.List([1, 2, 3]);
        await CrawlAsync();
        var before = await StateAsync();

        _site.List();
        _clock.Current = _start + _sweepInterval;
        var outcome = await CrawlAsync(refreshPerPoll: 3);

        Assert.Equal([new ModHubGameCrawl(_game, ModHubGameCrawlResult.Unreadable)], outcome.Games);
        Assert.Equal([1, 2, 3], await StoredIdsAsync());

        var after = await StateAsync();
        Assert.Equal(before.SweepCompletedAt, after.SweepCompletedAt);
        Assert.Equal(before.PolledAt, after.PolledAt);
        Assert.Equal(before.HeadModIds, after.HeadModIds);
        Assert.Null(after.SweepNextPage);
    }

    [Fact]
    public async Task Fewer_than_five_unreadable_mods_in_a_row_are_skipped()
    {
        _site.List([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        _site.UnreadableMods.UnionWith([1, 2, 3, 4, 6, 7, 8, 9]);

        var outcome = await CrawlAsync();

        Assert.Equal([new ModHubGameCrawl(_game, ModHubGameCrawlResult.Crawled)], outcome.Games);
        Assert.Equal([5, 10], await StoredIdsAsync());
        Assert.NotNull((await StateAsync()).SweepCompletedAt);
    }

    [Fact]
    public async Task The_fifth_unreadable_mod_in_a_row_stops_the_game()
    {
        _site.List([1, 2], [3, 4, 5, 6, 7, 8]);
        _site.UnreadableMods.UnionWith([3, 4, 5, 6, 7]);

        var outcome = await CrawlAsync();

        Assert.Equal([new ModHubGameCrawl(_game, ModHubGameCrawlResult.Unreadable)], outcome.Games);
        Assert.DoesNotContain(8, _site.ModsRead);
        Assert.Equal([1, 2], await StoredIdsAsync());
        Assert.Equal(1, (await StateAsync()).SweepNextPage);
    }

    [Fact]
    public async Task A_game_that_fails_does_not_stop_the_next()
    {
        var unavailableGame = $"t{Guid.NewGuid():N}";
        _site.List([1, 2]);
        _site.UnavailableGames.Add(unavailableGame);

        var outcome = await CrawlAsync(games: [unavailableGame, _game]);

        Assert.Equal(
            [new ModHubGameCrawl(unavailableGame, ModHubGameCrawlResult.Unavailable), new ModHubGameCrawl(_game, ModHubGameCrawlResult.Crawled)],
            outcome.Games);
        Assert.Equal([1, 2], await StoredIdsAsync());
    }

    [Fact]
    public async Task A_run_while_another_holds_the_lock_does_nothing()
    {
        _site.List([1, 2]);

        await using var other = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(DatabaseFixture.ConnectionString) { Pooling = false }.ConnectionString);
        await other.OpenAsync();
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_lock({AdvisoryLockSpaces.ModHubCrawl}, 0)", other))
        {
            await command.ExecuteNonQueryAsync();
        }

        var outcome = await CrawlAsync();

        Assert.True(outcome.WasBusy);
        Assert.Empty(outcome.Games);
        Assert.Empty(_site.PagesRead);
        Assert.Empty(await StoredIdsAsync());
    }

    [Fact]
    public async Task A_repeated_run_changes_nothing()
    {
        _site.List([1, 2, 3], [4, 5]);
        await CrawlAsync();
        var mods = await StoredModsAsync();
        var state = await StateAsync();

        _site.ForgetRequests();
        await CrawlAsync();

        Assert.Empty(_site.ModsRead);
        Assert.Equal(mods, await StoredModsAsync());

        var again = await StateAsync();
        Assert.Equal(state.SweepCompletedAt, again.SweepCompletedAt);
        Assert.Equal(state.PolledAt, again.PolledAt);
        Assert.Equal(state.HeadModIds, again.HeadModIds);
        Assert.Null(again.SweepNextPage);
    }


    private async Task<ModHubCrawlOutcome> CrawlAsync(
        IReadOnlyList<string>? games = null,
        int pollPageLimit = 3,
        int refreshPerPoll = 0,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = fixture.CreateDbContext();
        var crawler = new ModHubCrawler(dbContext, _site, _clock, NullLogger<ModHubCrawler>.Instance);
        var settings = new ModHubCrawlSettings(games ?? [_game], _sweepInterval, pollPageLimit, refreshPerPoll);

        return await crawler.CrawlAsync(settings, cancellationToken);
    }

    private async Task<ModHubCrawlState> StateAsync()
    {
        await using var dbContext = fixture.CreateDbContext();

        return await dbContext.ModHubCrawlStates.AsNoTracking().SingleAsync(x => x.Game == _game);
    }

    private async Task<List<int>> StoredIdsAsync()
    {
        return [.. (await StoredModsAsync()).Select(x => x.ModHubId)];
    }

    private async Task<StoredMod> StoredAsync(int modHubId)
    {
        return (await StoredModsAsync()).Single(x => x.ModHubId == modHubId);
    }

    private async Task<List<StoredMod>> StoredModsAsync()
    {
        await using var dbContext = fixture.CreateDbContext();

        var mods = await dbContext.ModHubMods
            .AsNoTracking()
            .Where(x => x.Game == _game)
            .OrderBy(x => x.ModHubId)
            .ToListAsync();

        return [.. mods.Select(x => new StoredMod(x.ModHubId, x.Version, x.FetchedAt))];
    }


    private sealed record StoredMod(int ModHubId, string Version, DateTimeOffset FetchedAt);

    private sealed class Clock : ITimeService
    {
        public DateTime Current { get; set; }

        public DateTime Now() => Current;
    }
}
