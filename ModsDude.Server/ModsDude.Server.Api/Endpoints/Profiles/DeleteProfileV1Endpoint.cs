using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Profiles;

public class DeleteProfileV1Endpoint : IEndpoint
{
    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapDelete("repos/{repoId:guid}/profiles/{profileId:guid}", Delete)
            .WithTags("Profiles")
            .RequireRepoLevel(RepoMembershipLevel.Admin);
    }


    private static async Task<Results<Ok, BadRequest<CustomProblemDetails>>> Delete(
        Guid repoId, Guid profileId,
        ApplicationDbContext dbContext,
        IUnitOfWork unitOfWork,
        ILogger<DeleteProfileV1Endpoint> logger,
        CancellationToken cancellationToken)
    {
        var profile = await dbContext.Profiles.GetAsync(new RepoId(repoId), new ProfileId(profileId), cancellationToken);
        // Already gone, which is what was asked for: a repeat of this request gets the same answer.
        if (profile is null)
        {
            return TypedResults.Ok();
        }

        // Reached from the archive and nowhere else. Archiving first is what makes losing a profile's
        // whole history a second, deliberate act rather than a click away from a list somebody is
        // browsing - see IArchivable.
        if (profile.IsArchived is false)
        {
            return TypedResults.BadRequest(Problems.NotArchived("Profile", profileId));
        }

        // The database enforces this too - both foreign keys onto a profile from the savegame
        // aggregate are Restrict - so this check exists to make the refusal readable rather than to
        // make it true. Reported the way ModVersionInUse is, and racing past it between the check
        // and the commit still lands on the foreign key.
        if (await dbContext.Savegames.CheckIfUsedBySavegameAsync(dbContext.SavegameSnapshots, new RepoId(repoId), new ProfileId(profileId), cancellationToken))
        {
            return TypedResults.BadRequest(Problems.ProfileInUseBySavegame(new RepoId(repoId), new ProfileId(profileId)));
        }

        dbContext.Profiles.Remove(profile);

        try
        {
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            dbContext.ChangeTracker.Clear();

            // Deleted by a concurrent request is the outcome that was asked for.
            if (await dbContext.Profiles.AnyAsync(x => x.RepoId == profile.RepoId && x.Id == profile.Id, cancellationToken) is false)
            {
                return TypedResults.Ok();
            }

            logger.LogInformation(exception, "Deleting profile {Profile} of repo {Repo} raced another change to it.", profileId, repoId);

            return TypedResults.BadRequest(Problems.ProfileChanged);
        }
        catch (DbUpdateException exception) when (exception.IsForeignKeyViolation())
        {
            return TypedResults.BadRequest(Problems.ProfileInUseBySavegame(new RepoId(repoId), new ProfileId(profileId)));
        }

        return TypedResults.Ok();
    }
}
