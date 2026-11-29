using Microsoft.AspNetCore.Http.HttpResults;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Savegames;

/// <summary>
/// A savegame's history, newest first.
/// </summary>
/// <remarks>
/// Readable at Guest, like a profile's history and for the same reason: somebody who only ever takes
/// a copy of a save still needs to know what happened to it, and which snapshot to ask to have back
/// when the current one turns out to be broken.
/// </remarks>
public class GetSavegameSnapshotsV1Endpoint : IEndpoint
{
    private const int _defaultLimit = 50;
    private const int _maximumLimit = 200;


    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapGet("repos/{repoId:guid}/savegames/{savegameId:guid}/snapshots", Get)
            .WithTags("Savegames")
            .RequireRepoLevel(RepoMembershipLevel.Guest);
    }


    /// <param name="cursor">From a previous response's <c>NextCursor</c>.</param>
    private static async Task<Results<Ok<GetSavegameSnapshotsResponse>, BadRequest<CustomProblemDetails>>> Get(
        Guid repoId, Guid savegameId,
        string? cursor, int? limit,
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken)
    {
        SnapshotCursor? after = null;
        if (cursor is not null && PageCursor.TryDecode(cursor, out after) is false)
        {
            return TypedResults.BadRequest(Problems.InvalidCursor(cursor));
        }

        var savegame = await dbContext.Savegames.GetAsync(new RepoId(repoId), new SavegameId(savegameId), cancellationToken);
        if (savegame is null)
        {
            return TypedResults.BadRequest(Problems.NotFound.With(x => x.Detail = $"No savegame '{savegameId}' found in repo '{repoId}'"));
        }

        var pageSize = Math.Clamp(limit ?? _defaultLimit, 1, _maximumLimit);

        var page = await dbContext.SavegameSnapshots.GetHistoryAsync(
            savegame.RepoId, savegame.Id,
            after is null ? null : new SavegameSnapshotNumber(after.Before),
            pageSize,
            cancellationToken);

        var snapshots = await SavegameReads.ToDtosAsync(dbContext, savegame.RepoId, page.Items, cancellationToken);

        return TypedResults.Ok(new GetSavegameSnapshotsResponse(
            snapshots,
            savegame.HeadSnapshot.Value,
            page.HasMore ? PageCursor.Encode(new SnapshotCursor(page.Items[^1].Number.Value)) : null));
    }


    /// <param name="HeadSnapshot">
    /// Which of them is current. Carried so that a history page does not have to infer "this is the
    /// live one" from the first row of a listing it may have paged into - and it could not infer it
    /// from the highest number either, since a restore makes the newest row the head while an older
    /// number is what it was copied from.
    /// </param>
    /// <param name="NextCursor">Asks for the next older page; <c>null</c> once no older snapshot remains.</param>
    public record GetSavegameSnapshotsResponse(IEnumerable<SavegameSnapshotDto> Snapshots, int HeadSnapshot, string? NextCursor);


    /// <summary>The oldest snapshot read. A keyset, so a check-in between pages never repeats a row.</summary>
    private sealed record SnapshotCursor(int Before);
}
