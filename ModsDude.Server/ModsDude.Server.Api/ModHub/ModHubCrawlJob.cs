using Hangfire;
using Microsoft.Extensions.Options;
using ModsDude.Server.ModHub;

namespace ModsDude.Server.Api.ModHub;

/// <summary>The ModHub crawl as Hangfire runs it. The work lives in <see cref="IModHubCrawler"/>.</summary>
public class ModHubCrawlJob(
    IModHubCrawler crawler,
    IOptions<ModHubOptions> options,
    ILogger<ModHubCrawlJob> logger)
{
    public const string JobId = "modhub-crawl";


    /// <summary>
    /// Registers the job, or removes it when the crawler is disabled or has nothing to crawl.
    /// Idempotent, like <see cref="Maintenance.RetentionJobs.Register"/>.
    /// </summary>
    public static void Register(IRecurringJobManager recurringJobs, ModHubOptions options, ILogger logger)
    {
        if (options.Enabled is false)
        {
            recurringJobs.RemoveIfExists(JobId);
            logger.LogInformation("The ModHub crawler is disabled; stored ModHub data will not change.");
            return;
        }

        if (options.Games.Count == 0)
        {
            recurringJobs.RemoveIfExists(JobId);
            logger.LogWarning("The ModHub crawler has no games configured (ModHub:Games); nothing will be crawled.");
            return;
        }

        var jobOptions = new RecurringJobOptions
        {
            TimeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone)
        };

        recurringJobs.AddOrUpdate<ModHubCrawlJob>(JobId, x => x.CrawlAsync(CancellationToken.None), options.PollCron, jobOptions);
    }


    // Not retried: a failure is logged per game, and the next run is never far off. Not guarded by
    // DisableConcurrentExecution either, because the PostgreSQL storage gives up a distributed lock after
    // ten minutes and a backfill takes hours; the crawler holds a lock of its own instead.
    [AutomaticRetry(Attempts = 0)]
    public async Task CrawlAsync(CancellationToken cancellationToken)
    {
        // Checked here as well as at registration: removing the recurring job leaves one already
        // queued, or requeued after a shutdown mid-crawl, to run.
        if (options.Value.Enabled is false)
        {
            logger.LogInformation("The ModHub crawler is disabled; skipping this run.");
            return;
        }

        var settings = new ModHubCrawlSettings(
            options.Value.Games, options.Value.SweepInterval, options.Value.PollPageLimit, options.Value.RefreshPerPoll);

        await crawler.CrawlAsync(settings, cancellationToken);
    }
}
