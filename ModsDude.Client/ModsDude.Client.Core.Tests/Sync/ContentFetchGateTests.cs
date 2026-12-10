using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Tests.Sync;

public class ContentFetchGateTests
{
    private const string _store = "C:\\ModsDude\\store";
    private const string _hash = "aa01";


    [Fact]
    public async Task Two_callers_wanting_one_blob_share_one_fetch()
    {
        var gate = new ContentFetchGate();
        var release = new TaskCompletionSource();
        var runs = 0;

        Task Fetch(ContentFetchContext context)
        {
            Interlocked.Increment(ref runs);

            return release.Task;
        }

        var first = gate.RunAsync(_store, _hash, background: false, Fetch, null, CancellationToken.None);
        var second = gate.RunAsync(_store, _hash.ToUpperInvariant(), background: false, Fetch, null, CancellationToken.None);

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_joined_fetch_keeps_going_when_the_caller_that_started_it_gives_up()
    {
        var gate = new ContentFetchGate();
        var release = new TaskCompletionSource();
        CancellationToken fetchToken = default;
        using var ahead = new CancellationTokenSource();

        Task Fetch(ContentFetchContext context)
        {
            fetchToken = context.CancellationToken;

            return release.Task.WaitAsync(context.CancellationToken);
        }

        var background = gate.RunAsync(_store, _hash, background: true, Fetch, null, ahead.Token);
        var apply = gate.RunAsync(_store, _hash, background: false, Fetch, null, CancellationToken.None);

        ahead.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => background);

        Assert.False(fetchToken.IsCancellationRequested);

        release.SetResult();
        await apply.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_fetch_nobody_waits_for_any_more_is_cancelled()
    {
        var gate = new ContentFetchGate();
        var started = new TaskCompletionSource<CancellationToken>();
        using var cancellation = new CancellationTokenSource();

        Task Fetch(ContentFetchContext context)
        {
            started.SetResult(context.CancellationToken);

            return Task.Delay(Timeout.Infinite, context.CancellationToken);
        }

        var run = gate.RunAsync(_store, _hash, background: true, Fetch, null, cancellation.Token);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task The_fetch_is_background_only_while_every_caller_is()
    {
        var gate = new ContentFetchGate();
        var release = new TaskCompletionSource();
        var context = new TaskCompletionSource<ContentFetchContext>();
        using var apply = new CancellationTokenSource();

        Task Fetch(ContentFetchContext fetch)
        {
            context.SetResult(fetch);

            return release.Task;
        }

        var background = gate.RunAsync(_store, _hash, background: true, Fetch, null, CancellationToken.None);
        var priority = (await context.Task.WaitAsync(TimeSpan.FromSeconds(5))).Priority;

        Assert.True(priority.IsBackground);

        var joined = gate.RunAsync(_store, _hash, background: false, Fetch, null, apply.Token);

        Assert.False(priority.IsBackground);

        apply.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);

        Assert.True(priority.IsBackground);

        release.SetResult();
        await background.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_failed_fetch_is_not_inherited_by_the_next_caller()
    {
        var gate = new ContentFetchGate();
        var attempts = 0;

        Task Fetch(ContentFetchContext context)
            => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new IOException("The disk went away."))
                : Task.CompletedTask;

        await Assert.ThrowsAsync<IOException>(() => gate.RunAsync(_store, _hash, background: false, Fetch, null, CancellationToken.None));
        await gate.RunAsync(_store, _hash, background: false, Fetch, null, CancellationToken.None);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Every_caller_hears_the_bytes_the_fetch_reports()
    {
        var gate = new ContentFetchGate();
        var release = new TaskCompletionSource();
        var context = new TaskCompletionSource<ContentFetchContext>();
        var first = new List<FetchedBytes>();
        var second = new List<FetchedBytes>();

        Task Fetch(ContentFetchContext fetch)
        {
            context.SetResult(fetch);

            return release.Task;
        }

        var one = gate.RunAsync(_store, _hash, background: false, Fetch, new SynchronousProgress<FetchedBytes>(first.Add), CancellationToken.None);
        var reporter = (await context.Task.WaitAsync(TimeSpan.FromSeconds(5))).Progress;
        var two = gate.RunAsync(_store, _hash, background: false, Fetch, new SynchronousProgress<FetchedBytes>(second.Add), CancellationToken.None);

        reporter.Report(new FetchedBytes(5, 10));
        release.SetResult();
        await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([new FetchedBytes(5, 10)], first);
        Assert.Equal([new FetchedBytes(5, 10)], second);
    }
}
