using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.EntityTypeConfigurations;
using ModsDude.Server.Persistence.Extensions;

namespace ModsDude.Server.Persistence.Tags;

/// <summary>
/// Saves the context's changes after giving a new or renamed user or repo a tag that is free under its
/// name key. The entity keeps its tag where it can.
/// </summary>
public static class TagAssignment
{
    /// <summary>The unique index makes a shared tag impossible; this retries a lost race for a free one.</summary>
    private const int _maximumAttempts = 3;


    /// <returns>False, with nothing saved, when every tag under the user's name key is taken.</returns>
    public static Task<bool> SaveWithFreeTagAsync(this ApplicationDbContext dbContext, User user, ILogger logger, CancellationToken cancellationToken)
    {
        return dbContext.SaveWithFreeTagAsync(
            user,
            (nameKey, token) => dbContext.Users
                .Where(x => x.NameKey == nameKey && x.Id != user.Id)
                .Select(x => x.Tag)
                .ToListAsync(token),
            UserConstraints.TagIndex,
            logger,
            cancellationToken);
    }

    /// <returns>False, with nothing saved, when every tag under the repo's name key is taken.</returns>
    public static Task<bool> SaveWithFreeTagAsync(this ApplicationDbContext dbContext, Repo repo, ILogger logger, CancellationToken cancellationToken)
    {
        return dbContext.SaveWithFreeTagAsync(
            repo,
            (nameKey, token) => dbContext.Repos
                .Where(x => x.NameKey == nameKey && x.Id != repo.Id)
                .Select(x => x.Tag)
                .ToListAsync(token),
            RepoConstraints.TagIndex,
            logger,
            cancellationToken);
    }


    private static async Task<bool> SaveWithFreeTagAsync(
        this ApplicationDbContext dbContext,
        ITagged entity,
        Func<NameKey, CancellationToken, Task<List<FourDigitTag>>> findTakenTags,
        string tagIndex,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var taken = (await findTakenTags(entity.NameKey, cancellationToken)).ToHashSet();

            if (FourDigitTag.Choose(entity.TagSeed, entity.Tag, taken) is not FourDigitTag free)
            {
                return false;
            }

            entity.AssignTag(free);

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);

                return true;
            }
            catch (DbUpdateException exception) when (exception.IsUniqueViolation(tagIndex) && attempt < _maximumAttempts)
            {
                logger.LogInformation(exception, "Tag {Tag} for {Entity} was taken concurrently on attempt {Attempt}; choosing again.",
                    free.Value, entity.GetType().Name, attempt);
            }
        }
    }
}
