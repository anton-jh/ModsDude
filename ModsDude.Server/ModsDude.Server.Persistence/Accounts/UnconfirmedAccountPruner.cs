using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModsDude.Server.Application.Services;
using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Persistence.Accounts;

/// <summary>
/// Removes sign-ups whose email was never confirmed, and gives back the invite uses and trust code
/// they redeemed. Each one is removed in one save guarded by the account's concurrency stamp, so a
/// confirmation that lands first wins, and a repeated or concurrent run finds nothing left to do.
/// </summary>
public class UnconfirmedAccountPruner(
    ApplicationDbContext dbContext,
    ITimeService timeService,
    ILogger<UnconfirmedAccountPruner> logger)
    : IUnconfirmedAccountPruner
{
    public static readonly TimeSpan ConfirmationPeriod = TimeSpan.FromDays(7);


    public async Task<UnconfirmedAccountPruneResult> PruneAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeService.Now() - ConfirmationPeriod;

        var unconfirmed = await dbContext.UserAccounts
            .AsNoTracking()
            .Where(x => !x.EmailConfirmed)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var unconfirmedIds = unconfirmed.Select(x => new UserId(x)).ToList();

        var due = await dbContext.Users
            .AsNoTracking()
            .Where(x => unconfirmedIds.Contains(x.Id) && x.Created < cutoff)
            .OrderBy(x => x.Created)
            .ThenBy(x => x.Id)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var pruned = 0;

        foreach (var userId in due)
        {
            if (await PruneAsync(userId, cancellationToken))
            {
                pruned++;
            }

            dbContext.ChangeTracker.Clear();
        }

        return new UnconfirmedAccountPruneResult(pruned, due.Count - pruned);
    }


    private async Task<bool> PruneAsync(UserId userId, CancellationToken cancellationToken)
    {
        var account = await dbContext.UserAccounts.FirstOrDefaultAsync(x => x.Id == userId.Value, cancellationToken);
        var user = await dbContext.Users.GetAsync(userId, cancellationToken);

        if (account is null || account.EmailConfirmed || user is null)
        {
            logger.LogInformation("Unconfirmed account {UserId} was confirmed or removed before it could be pruned.", userId.Value);
            return false;
        }

        var memberships = user.RepoMemberships.ToList();
        var repoIds = memberships.Select(x => x.RepoId).ToList();
        var inviteIds = memberships.Where(x => x.InviteId is not null).Select(x => x.InviteId!.Value).ToList();

        var repos = new Dictionary<RepoId, Repo>();
        foreach (var repoId in repoIds)
        {
            repos.Add(repoId, await dbContext.Repos.GetAsync(repoId, cancellationToken)
                ?? throw new InvalidOperationException($"Repo '{repoId.Value}' of membership of user '{userId.Value}' was not found."));
        }

        var invites = await dbContext.RepoInvites
            .Where(x => inviteIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var trustCodes = await dbContext.TrustCodes
            .Where(x => x.RedeemedBy == userId)
            .ToListAsync(cancellationToken);

        try
        {
            foreach (var membership in memberships)
            {
                repos[membership.RepoId].UndoJoin(userId, membership.InviteId is { } inviteId ? invites[inviteId] : null);
            }

            foreach (var trustCode in trustCodes)
            {
                trustCode.Release();
            }

            dbContext.UserAccounts.Remove(account);
            dbContext.Users.Remove(user);

            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DomainValidationException exception)
        {
            logger.LogWarning(exception, "Unconfirmed account {UserId} could not be pruned.", userId.Value);
            return false;
        }
        catch (DbUpdateConcurrencyException exception)
        {
            logger.LogInformation(exception, "Unconfirmed account {UserId} changed while it was being pruned.", userId.Value);
            return false;
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "Unconfirmed account {UserId} could not be pruned.", userId.Value);
            return false;
        }

        logger.LogInformation("Pruned unconfirmed account {UserId}, giving back {InviteCount} invite uses and {TrustCodeCount} trust codes.",
            userId.Value, invites.Count, trustCodes.Count);

        return true;
    }
}
