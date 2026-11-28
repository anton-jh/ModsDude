using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Savegames;

/// <summary>
/// Deletes a savegame, its whole history and its whole log of claims.
/// </summary>
/// <remarks>
/// <para>
/// <b>The one destructive operation in this aggregate</b>, and deliberately the only one: a
/// check-in supersedes, a restore copies forward, and pruning keeps the head and everything
/// labelled. Deleting a savegame is somebody saying the whole thing is finished with, so the
/// snapshots and the claims go with it - a claim log for a savegame that no longer exists is not a
/// record of anything.
/// </para>
/// <para>
/// <b>It does not refuse over an open claim.</b> Somebody holding a save that the group has decided
/// to delete is a conversation, not a constraint, and a delete that could be blocked by a claim
/// nobody has renewed since March would be blocked for good.
/// </para>
/// <para>
/// The blobs are not deleted here. They are addressed by content and several snapshots can name one,
/// so storage maintenance removes them once nothing refers to them - the same bargain as a deleted
/// mod's file.
/// </para>
/// </remarks>
public class DeleteSavegameV1Endpoint : IEndpoint
{
    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapDelete("repos/{repoId:guid}/savegames/{savegameId:guid}", Delete)
            .WithTags("Savegames")
            .RequireRepoLevel(RepoMembershipLevel.Admin);
    }


    private static async Task<Results<Ok, BadRequest<CustomProblemDetails>>> Delete(
        Guid repoId, Guid savegameId,
        ApplicationDbContext dbContext,
        IUnitOfWork unitOfWork,
        ILogger<DeleteSavegameV1Endpoint> logger,
        CancellationToken cancellationToken)
    {
        var savegame = await dbContext.Savegames.GetAsync(new RepoId(repoId), new SavegameId(savegameId), cancellationToken);
        // Already gone, which is what was asked for: a repeat of this request gets the same answer.
        if (savegame is null)
        {
            return TypedResults.Ok();
        }

        // Reached from the archive and nowhere else. What goes here is somebody's backups, so it is a
        // second deliberate act rather than a click on a list - see IArchivable.
        if (savegame.IsArchived is false)
        {
            return TypedResults.BadRequest(Problems.NotArchived("Savegame", savegameId));
        }

        // The snapshots and the claims go with it by cascade, in the database rather than here, so
        // that a savegame cannot be left half-deleted by a request that stopped between two loops.
        dbContext.Savegames.Remove(savegame);

        try
        {
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            dbContext.ChangeTracker.Clear();

            // Deleted by a concurrent request is the outcome that was asked for.
            if (await dbContext.Savegames.AnyAsync(x => x.RepoId == savegame.RepoId && x.Id == savegame.Id, cancellationToken) is false)
            {
                return TypedResults.Ok();
            }

            logger.LogInformation(exception, "Deleting savegame {Savegame} of repo {Repo} raced another change to it.", savegameId, repoId);

            return TypedResults.BadRequest(Problems.SavegameChanged);
        }

        return TypedResults.Ok();
    }
}
