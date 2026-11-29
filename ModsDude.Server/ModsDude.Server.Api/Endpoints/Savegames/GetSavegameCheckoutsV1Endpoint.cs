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
/// Who has had a savegame, and when, newest first.
/// </summary>
/// <remarks>
/// <para>
/// The other half of the timeline the snapshots listing gives. Check-ins are already history - they
/// are snapshots - so only the taking half needs a log of its own, and
/// <see cref="SavegameSnapshotDto.CheckoutId"/> is what lets a client interleave the two into one
/// sequence rather than showing them as two lists.
/// </para>
/// <para>
/// <b><see cref="SavegameCheckoutDto.Status"/> is folded here, not in the client.</b> It is derived
/// from an expiry against a clock, and a client's clock is not the one the claim was written by -
/// so a save that reads as held on one machine would read as stale on another, which is exactly the
/// disagreement the claim exists to prevent.
/// </para>
/// </remarks>
public class GetSavegameCheckoutsV1Endpoint : IEndpoint
{
    private const int _defaultLimit = 50;
    private const int _maximumLimit = 200;


    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapGet("repos/{repoId:guid}/savegames/{savegameId:guid}/checkouts", Get)
            .WithTags("Savegames")
            .RequireRepoLevel(RepoMembershipLevel.Guest);
    }


    /// <param name="cursor">From a previous response's <c>NextCursor</c>.</param>
    private static async Task<Results<Ok<GetSavegameCheckoutsResponse>, BadRequest<CustomProblemDetails>>> Get(
        Guid repoId, Guid savegameId,
        string? cursor, int? limit,
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken)
    {
        CheckoutCursor? after = null;
        if (cursor is not null
            && (PageCursor.TryDecode(cursor, out after) is false || after.TakenAt.Offset != TimeSpan.Zero))
        {
            return TypedResults.BadRequest(Problems.InvalidCursor(cursor));
        }

        var savegame = await dbContext.Savegames.GetAsync(new RepoId(repoId), new SavegameId(savegameId), cancellationToken);
        if (savegame is null)
        {
            return TypedResults.BadRequest(Problems.NotFound.With(x => x.Detail = $"No savegame '{savegameId}' found in repo '{repoId}'"));
        }

        var pageSize = Math.Clamp(limit ?? _defaultLimit, 1, _maximumLimit);

        var page = await dbContext.SavegameCheckouts.GetHistoryAsync(
            savegame.RepoId, savegame.Id,
            after is null ? null : (after.TakenAt, new SavegameCheckoutId(after.Id)),
            pageSize,
            cancellationToken);

        var checkouts = await SavegameReads.ToDtosAsync(dbContext, page.Items, cancellationToken);

        return TypedResults.Ok(new GetSavegameCheckoutsResponse(
            checkouts,
            page.HasMore ? PageCursor.Encode(new CheckoutCursor(page.Items[^1].TakenAt, page.Items[^1].Id.Value)) : null));
    }


    /// <param name="NextCursor">Asks for the next older page; <c>null</c> once no older claim remains.</param>
    public record GetSavegameCheckoutsResponse(IEnumerable<SavegameCheckoutDto> Checkouts, string? NextCursor);


    /// <summary>The oldest claim read, with its id to break a tie on the moment it was taken.</summary>
    private sealed record CheckoutCursor(DateTimeOffset TakenAt, Guid Id);
}
