namespace ModsDude.Server.ModHub;

public interface IModHubCrawler
{
    Task<ModHubCrawlOutcome> CrawlAsync(ModHubCrawlSettings settings, CancellationToken cancellationToken);
}


/// <param name="Games">ModHub's codes for the games to crawl, crawled in this order.</param>
public sealed record ModHubCrawlSettings(
    IReadOnlyList<string> Games,
    TimeSpan SweepInterval,
    int PollPageLimit,
    int RefreshPerPoll);

/// <param name="WasBusy">Whether another run held the lock, so this one did nothing at all.</param>
public sealed record ModHubCrawlOutcome(bool WasBusy, IReadOnlyList<ModHubGameCrawl> Games);

public sealed record ModHubGameCrawl(string Game, ModHubGameCrawlResult Result);

public enum ModHubGameCrawlResult
{
    Crawled,
    Unavailable,
    Unreadable,
    Failed
}
