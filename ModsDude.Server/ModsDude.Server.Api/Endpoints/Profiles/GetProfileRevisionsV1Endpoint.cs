using Microsoft.AspNetCore.Http.HttpResults;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Profiles;

/// <summary>
/// A profile's history, newest first.
/// </summary>
/// <remarks>
/// Readable at Guest. Somebody who syncs a profile without curating it is exactly the person who
/// wants to know what changed under them and when - and, when a save breaks their game, which
/// revision to ask an editor to restore.
/// </remarks>
public class GetProfileRevisionsV1Endpoint : IEndpoint
{
    private const int _defaultLimit = 50;
    private const int _maximumLimit = 200;


    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapGet("repos/{repoId:guid}/profiles/{profileId:guid}/revisions", Get)
            .WithTags("Profiles")
            .RequireRepoLevel(RepoMembershipLevel.Guest);
    }


    /// <param name="cursor">From a previous response's <c>NextCursor</c>.</param>
    private static async Task<Results<Ok<GetProfileRevisionsResponse>, BadRequest<CustomProblemDetails>>> Get(
        Guid repoId, Guid profileId,
        string? cursor, int? limit,
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken)
    {
        RevisionCursor? after = null;
        if (cursor is not null && PageCursor.TryDecode(cursor, out after) is false)
        {
            return TypedResults.BadRequest(Problems.InvalidCursor(cursor));
        }

        var profile = await dbContext.Profiles.GetAsync(new RepoId(repoId), new ProfileId(profileId), cancellationToken);
        if (profile is null)
        {
            return TypedResults.BadRequest(Problems.NotFound.With(x => x.Detail = $"No profile '{profileId}' found in repo '{repoId}'"));
        }

        var pageSize = Math.Clamp(limit ?? _defaultLimit, 1, _maximumLimit);

        var page = await ProfileRevisionReads.GetHistoryAsync(
            dbContext, profile.RepoId, profile.Id,
            after is null ? null : new RevisionNumber(after.Before),
            pageSize,
            cancellationToken);

        return TypedResults.Ok(new GetProfileRevisionsResponse(
            page.Items,
            profile.HeadRevision.Value,
            page.HasMore ? PageCursor.Encode(new RevisionCursor(page.Items[^1].Number)) : null));
    }


    /// <param name="HeadRevision">
    /// Which of them is current. Carried so that a history page does not have to infer "this is the
    /// live one" from the first row of a listing it may have paged into.
    /// </param>
    /// <param name="NextCursor">Asks for the next older page; <c>null</c> once no older revision remains.</param>
    public record GetProfileRevisionsResponse(IEnumerable<ProfileRevisionDto> Revisions, int HeadRevision, string? NextCursor);


    /// <summary>The oldest revision read. A keyset, so a revision saved between pages is never read twice.</summary>
    private sealed record RevisionCursor(int Before);
}
