using Microsoft.AspNetCore.Http.HttpResults;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Mods;

/// <summary>
/// Which registered versions the repo's profiles actually depend on, so the Manage page can offer an
/// "Unused" filter and tell someone whether a delete will be refused before they try it.
/// </summary>
/// <remarks>
/// <para>
/// A resource of its own rather than a field on <see cref="ModDto"/>. The mod list is a feed of
/// changes to versions, and usage changes when a *profile* is
/// edited, not when a version is. Putting it on the version would leave every incremental sync
/// showing usage from whenever the row last changed — or force a change to every version a profile
/// save touches, which for a profile of two thousand mods writes two thousand rows and turns the
/// delta into a full listing. Two facts with different lifetimes, so two resources.
/// </para>
/// <para>
/// It is deliberately not authoritative. The delete endpoints refuse a version a profile depends on
/// and the foreign key refuses it again underneath them; this exists to show the user the truth
/// before they try, not to enforce anything.
/// </para>
/// </remarks>
public class GetModUsageV1Endpoint : IEndpoint
{
    /// <summary>
    /// Larger than the mod listing's, because a usage row is two identifiers and a count rather than
    /// a version's whole metadata, and this is read as a snapshot rather than page by page as the
    /// user scrolls.
    /// </summary>
    private const int _defaultLimit = 1000;

    private const int _maximumLimit = 5000;


    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        // A literal segment beats the parameter in `mods/{modId}`, and no mod route answers GET
        // anyway, so there is nothing for a mod called "usage" to shadow.
        return builder.MapGet("repos/{repoId:guid}/mods/usage", Get)
            .WithTags("Mods")
            .RequireRepoLevel(RepoMembershipLevel.Guest);
    }


    /// <param name="cursor">From a previous response's <c>NextCursor</c>.</param>
    public async Task<Results<Ok<GetModUsageResponse>, BadRequest<CustomProblemDetails>>> Get(
        Guid repoId,
        string? cursor,
        int? limit,
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken)
    {
        UsageCursor? after = null;
        if (cursor is not null
            && (PageCursor.TryDecode(cursor, out after) is false || after.IsValid is false))
        {
            return TypedResults.BadRequest(Problems.InvalidCursor(cursor));
        }

        var pageSize = Math.Clamp(limit ?? _defaultLimit, 1, _maximumLimit);

        var page = await dbContext.Database.GetModUsageAsync(
            new RepoId(repoId),
            after is null ? null : (new ModId(after.ModId), new ModVersionId(after.VersionId)),
            pageSize,
            cancellationToken);

        return TypedResults.Ok(GetModUsageResponse.From(
            page.Items,
            page.HasMore ? PageCursor.Encode(new UsageCursor(page.Items[^1].ModId.Value, page.Items[^1].VersionId.Value)) : null));
    }


    /// <param name="Profiles">
    /// Every profile, live or archived, that this page's rows name, in id order. Rows point into it by
    /// position, so each id is sent once per page rather than once per version.
    /// </param>
    /// <param name="Usage">
    /// One entry per version at least one profile pins, ordered by mod and then version. A version
    /// that does not appear is unused - but only once the whole listing has been read, so a client
    /// must exhaust <paramref name="NextCursor"/> before treating an absence as an answer. Acting on
    /// a partial view is the hazard this endpoint exists to remove.
    /// </param>
    /// <param name="NextCursor">
    /// <c>null</c> once the listing is exhausted. Unlike the mod listing there is no delta form: a
    /// dependency carries no timestamp of its own, and the whole set is small enough to refetch.
    /// </param>
    public record GetModUsageResponse(IReadOnlyList<Guid> Profiles, IReadOnlyList<ModUsageDto> Usage, string? NextCursor)
    {
        public static GetModUsageResponse From(IReadOnlyList<ModVersionUsage> items, string? nextCursor)
        {
            var profiles = items
                .SelectMany(x => x.HeadProfileIds)
                .Distinct()
                .OrderBy(x => x.Value)
                .ToList();
            var positions = profiles
                .Select((id, index) => (id, index))
                .ToDictionary(x => x.id, x => x.index);

            return new GetModUsageResponse(
                [.. profiles.Select(x => x.Value)],
                [.. items.Select(x => ModUsageDto.FromModel(x, positions))],
                nextCursor);
        }
    }


    /// <summary>The last version read. A keyset, so a profile saved between pages neither repeats nor skips a row.</summary>
    private sealed record UsageCursor(string ModId, string VersionId)
    {
        public bool IsValid => Domain.Mods.ModId.IsValid(ModId) && ModVersionId.IsValid(VersionId);
    }
}
