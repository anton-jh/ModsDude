using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModsDude.Client.Core.Activity;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Services;
using ModsDude.Client.Core.Tests.Stores;
using ModsDude.Client.Core.Tests.Users;

namespace ModsDude.Client.Core.Tests.Activity;

public class FriendActivityServiceTests
{
    private static readonly DateTimeOffset _monday = new(2026, 9, 21, 18, 0, 0, TimeSpan.Zero);


    /// <summary>
    /// A week of other people's evenings is history, not news: the first read an account ever makes
    /// is the baseline, and the column must not open on it.
    /// </summary>
    [Fact]
    public async Task The_first_read_ever_announces_nothing()
    {
        var harness = new Harness();
        harness.Client.Rows = [Row("alex", _monday)];

        await harness.Service.RefreshAsync(CancellationToken.None);

        Assert.Empty(harness.Announced);
        Assert.Empty(harness.Service.News);
        Assert.Single(harness.Service.Rows);
    }

    [Fact]
    public async Task A_change_after_the_first_read_is_announced_once()
    {
        var harness = new Harness();
        harness.Client.Rows = [Row("alex", _monday)];
        await harness.Service.RefreshAsync(CancellationToken.None);

        harness.Client.Rows = [Row("alex", _monday.AddHours(1))];
        await harness.Service.RefreshAsync(CancellationToken.None);
        await harness.Service.RefreshAsync(CancellationToken.None);

        var announced = Assert.Single(harness.Announced);
        Assert.Equal("alex", Assert.Single(announced).Activity.User.Id);
        Assert.Single(harness.Service.News);
    }

    /// <summary>
    /// A re-apply only moves the touched time, and the server says so by leaving the changed time
    /// alone - so it is not news, however recent.
    /// </summary>
    [Fact]
    public async Task A_row_touched_but_not_changed_is_not_news()
    {
        var harness = new Harness();
        harness.Client.Rows = [Row("alex", _monday)];
        await harness.Service.RefreshAsync(CancellationToken.None);

        harness.Client.Rows = [Row("alex", _monday, touchedAt: _monday.AddHours(3))];
        await harness.Service.RefreshAsync(CancellationToken.None);

        Assert.Empty(harness.Announced);
        Assert.Empty(harness.Service.News);
    }

    /// <summary>What happened while the app was closed is exactly what somebody opening it wants to hear.</summary>
    [Fact]
    public async Task What_changed_since_the_last_run_is_announced_on_the_first_read()
    {
        var harness = new Harness();
        harness.Seen.Set("me", _monday);
        harness.Client.Rows = [Row("alex", _monday.AddHours(2)), Row("bea", _monday.AddHours(-2))];

        await harness.Service.RefreshAsync(CancellationToken.None);

        var announced = Assert.Single(harness.Announced);
        Assert.Equal("alex", Assert.Single(announced).Activity.User.Id);
        Assert.Equal(_monday.AddHours(2), harness.Seen.Get("me"));
    }

    [Fact]
    public async Task A_start_of_play_while_the_app_was_closed_is_announced_once()
    {
        var harness = new Harness();
        harness.Seen.Set("me", _monday);
        harness.Time.SetUtcNow(_monday.AddHours(1).AddMinutes(1));
        harness.Client.Rows = [Playing("alex", changedAt: _monday.AddHours(-1), since: _monday.AddHours(1))];

        await harness.Service.RefreshAsync(CancellationToken.None);
        await harness.Service.RefreshAsync(CancellationToken.None);

        var news = Assert.Single(Assert.Single(harness.Announced));
        Assert.True(news.IsPlaying);
        Assert.True(Assert.Single(harness.Service.News).IsPlaying);
        Assert.Equal(_monday.AddHours(1), harness.Seen.Get("me"));
    }

    /// <summary>Whoever played it has gone, so there is nobody to join - but it is told, so never told later.</summary>
    [Fact]
    public async Task A_session_that_ended_while_the_app_was_closed_is_not_news()
    {
        var harness = new Harness();
        harness.Seen.Set("me", _monday);
        harness.Time.SetUtcNow(_monday.AddHours(5));
        harness.Client.Rows = [Playing("alex", changedAt: _monday.AddHours(-1), since: _monday.AddHours(1))];

        await harness.Service.RefreshAsync(CancellationToken.None);

        Assert.Empty(harness.Announced);
        Assert.Empty(harness.Service.News);
        Assert.Equal(_monday.AddHours(1), harness.Seen.Get("me"));
    }

    /// <summary>Nothing on the server moves when heartbeats stop, so the news must go by the clock.</summary>
    [Fact]
    public async Task A_playing_session_stops_being_news_when_it_runs_out_and_the_lists_hear_of_it()
    {
        var harness = new Harness();
        harness.Seen.Set("me", _monday);
        harness.Time.SetUtcNow(_monday.AddHours(1).AddMinutes(1));
        harness.Client.Rows = [Playing("alex", changedAt: _monday.AddHours(-1), since: _monday.AddHours(1))];
        await harness.Service.RefreshAsync(CancellationToken.None);
        var changes = 0;
        harness.Service.Changed += (_, _) => changes++;

        harness.Time.Advance(FriendActivityService.TickInterval);
        harness.Time.Advance(FriendActivityService.TickInterval);
        harness.Time.Advance(TimeSpan.FromMinutes(5));

        Assert.True(changes >= 3);
        Assert.Empty(harness.Service.News);
    }

    [Fact]
    public async Task Signing_out_forgets_the_rows()
    {
        var harness = new Harness();
        harness.Client.Rows = [Row("alex", _monday)];
        await harness.Service.RefreshAsync(CancellationToken.None);

        harness.Service.ClearUserState();

        Assert.Empty(harness.Service.Rows);
        Assert.False(harness.Service.HasLoaded);
    }

    [Fact]
    public async Task A_read_still_out_when_the_user_changes_is_dropped()
    {
        var harness = new Harness();
        harness.Client.Rows = [Row("alex", _monday)];
        var gate = harness.Client.Hold();

        var refresh = harness.Service.RefreshAsync(CancellationToken.None);
        harness.Service.ClearUserState();
        gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Empty(harness.Service.Rows);
        Assert.False(harness.Service.HasLoaded);
    }


    private static GameActivityDto Row(string userId, DateTimeOffset changedAt, DateTimeOffset? touchedAt = null) => new()
    {
        User = new UserDto { Id = userId, DisplayName = userId, Tag = "0001" },
        Game = "_farming_simulator#fs25",
        RepoId = Guid.Empty,
        ProfileId = Guid.Empty,
        ProfileName = "Harvest",
        Kind = GameActivityKind.Activated,
        ChangedAt = changedAt,
        TouchedAt = touchedAt ?? changedAt
    };


    /// <summary>Playing since <paramref name="since"/>, with heartbeats until three minutes after it.</summary>
    private static GameActivityDto Playing(string userId, DateTimeOffset changedAt, DateTimeOffset since)
    {
        var row = Row(userId, changedAt, touchedAt: since);
        row.PlayingSince = since;
        row.PlayingUntil = since.AddMinutes(3);

        return row;
    }


    private sealed class Harness
    {
        public Harness()
        {
            Service = new FriendActivityService(
                Client,
                new FixedCurrentUser("me"),
                Seen,
                InlineStoreDispatcher.Instance,
                Time,
                NullLogger<FriendActivityService>.Instance);
            Service.Announced += (_, rows) => Announced.Add(rows);
        }

        public FakeActivityClient Client { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public MemorySeen Seen { get; } = new();
        public FriendActivityService Service { get; }
        public List<IReadOnlyList<FriendNews>> Announced { get; } = [];
    }

    private sealed class FakeActivityClient : IActivityClient
    {
        private TaskCompletionSource? _held;

        public List<GameActivityDto> Rows { get; set; } = [];

        public TaskCompletionSource Hold()
            => _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ICollection<GameActivityDto>> GetGameActivityV1Async(Guid? repoId = null, CancellationToken cancellationToken = default)
        {
            List<GameActivityDto> answer = [.. Rows];

            if (_held is { } held)
            {
                _held = null;
                await held.Task.WaitAsync(cancellationToken);
            }

            return answer;
        }

        public Task RecordGameActivityV1Async(RecordGameActivityRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ClearGameActivityV1Async(string game, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ReportPlayingV1Async(ReportPlayingRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class MemorySeen : IFriendActivitySeen
    {
        private readonly Dictionary<string, DateTimeOffset> _seen = [];

        public DateTimeOffset? Get(string userId) => _seen.TryGetValue(userId, out var until) ? until : null;

        public void Set(string userId, DateTimeOffset until) => _seen[userId] = until;
    }
}
