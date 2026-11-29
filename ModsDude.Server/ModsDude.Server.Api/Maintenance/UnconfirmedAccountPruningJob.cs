using Hangfire;
using ModsDude.Server.Persistence.Accounts;

namespace ModsDude.Server.Api.Maintenance;

/// <summary>
/// The daily removal of sign-ups whose email was never confirmed, as Hangfire runs it. The work lives
/// in <see cref="IUnconfirmedAccountPruner"/>.
/// </summary>
public class UnconfirmedAccountPruningJob(
    IUnconfirmedAccountPruner pruner,
    ILogger<UnconfirmedAccountPruningJob> logger)
{
    public const string JobId = "unconfirmed-account-pruning";

    /// <summary>Daily at 04:45 UTC, after token pruning.</summary>
    private const string _cron = "45 4 * * *";


    public static void Register(IRecurringJobManager recurringJobs)
    {
        recurringJobs.AddOrUpdate<UnconfirmedAccountPruningJob>(JobId, x => x.PruneAsync(CancellationToken.None), _cron);
    }


    // Each removal is guarded by concurrency tokens, so a retry or a second run by hand finds nothing left to do.
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    public async Task PruneAsync(CancellationToken cancellationToken)
    {
        var result = await pruner.PruneAsync(cancellationToken);

        logger.LogInformation("Pruned {PrunedCount} unconfirmed accounts; skipped {SkippedCount}.", result.Pruned, result.Skipped);
    }
}
