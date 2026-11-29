using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Profiles;

/// <summary>
/// A profile's history, as the API answers with it.
/// </summary>
/// <remarks>
/// <para>
/// The query itself lives in <see cref="ProfileRevisionExtensions"/>, with the rest of the
/// revision vocabulary and where the persistence suite can run it against a real PostgreSQL. This
/// is the mapping either side of it: rows in, DTOs out, and the authors named.
/// </para>
/// <para>
/// The authors are resolved in a second query rather than joined. A page of revisions has a handful
/// of distinct authors between them, and the join would have to produce a nullable value object
/// inside a projection, which is exactly the kind of expression a provider declines to translate.
/// The savegame snapshots played on each revision the same way: one query for the page, and one
/// for the names of the handful of savegames they belong to.
/// </para>
/// </remarks>
internal static class ProfileRevisionReads
{
    public static async Task<KeysetPage<ProfileRevisionDto>> GetHistoryAsync(
        ApplicationDbContext dbContext,
        RepoId repoId, ProfileId profileId,
        RevisionNumber? before, int limit,
        CancellationToken cancellationToken)
    {
        var page = await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, before, limit, cancellationToken);

        return new KeysetPage<ProfileRevisionDto>(
            await ToDtosAsync(dbContext, repoId, profileId, page.Items, cancellationToken),
            page.HasMore);
    }

    /// <summary>One revision's entry, or <c>null</c> where the profile has no such revision.</summary>
    public static async Task<ProfileRevisionDto?> GetAsync(
        ApplicationDbContext dbContext,
        RepoId repoId, ProfileId profileId, RevisionNumber number,
        CancellationToken cancellationToken)
    {
        var row = await dbContext.ProfileRevisions.GetRowAsync(repoId, profileId, number, cancellationToken);

        if (row is null)
        {
            return null;
        }

        var dtos = await ToDtosAsync(dbContext, repoId, profileId, [row], cancellationToken);

        return dtos[0];
    }



    private static async Task<List<ProfileRevisionDto>> ToDtosAsync(
        ApplicationDbContext dbContext,
        RepoId repoId, ProfileId profileId,
        IReadOnlyList<ProfileRevisionRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var names = await dbContext.Users.GetNameplatesAsync(
            [.. rows.Select(x => x.CreatedBy).Distinct()],
            cancellationToken);

        var played = await dbContext.SavegameSnapshots.GetDependentSavegameSnapshotsAsync(
            repoId, profileId, [.. rows.Select(x => x.Number)], cancellationToken);

        var savegameNames = await dbContext.Savegames.GetNamesAsync(
            repoId, [.. played.Select(x => x.SavegameId).Distinct()], cancellationToken);

        var playedByRevision = played.ToLookup(x => x.Revision);

        return
        [
            .. rows.Select(row => new ProfileRevisionDto(
                repoId.Value,
                profileId.Value,
                row.Number.Value,
                row.Created.UtcDateTime,
                UserDto.Of(row.CreatedBy, names.TryGetValue(row.CreatedBy, out var name) ? name : null),
                row.Label,
                row.Origin,
                row.SourceProfileId?.Value,
                row.SourceRevision?.Value,
                row.ModCount,
                new ProfileRevisionChangesDto(row.Added, row.Changed, row.Removed),
                row.DeletionScheduledFor,
                row.DeletionReason,
                [.. playedByRevision[row.Number].Select(x => new SavegameSnapshotRefDto(
                    x.SavegameId.Value,
                    savegameNames.TryGetValue(x.SavegameId, out var savegame) ? savegame.Value : x.SavegameId.Value.ToString(),
                    x.Number.Value))]))
        ];
    }
}
