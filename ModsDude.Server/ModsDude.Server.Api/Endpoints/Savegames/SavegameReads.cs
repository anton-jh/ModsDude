using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Savegames;

/// <summary>
/// A savegame, its snapshots and its claims, as the API answers with them.
/// </summary>
/// <remarks>
/// <para>
/// The queries themselves live in <see cref="SavegameExtensions"/>, with the rest of the savegame
/// vocabulary and where the persistence suite can run them against a real PostgreSQL. This is the
/// mapping either side of them: rows in, DTOs out, and the people named.
/// </para>
/// <para>
/// <b>Names are resolved in one further query, never joined and never per row.</b> A savegame list
/// is a handful of distinct people between all its heads and all its claims, and the join would have
/// to produce a nullable value object inside a projection - exactly the expression a provider
/// declines to translate. It is also what keeps the whole list to a fixed number of round trips:
/// savegames, their heads, their open claims, and the names, whatever the repo holds.
/// </para>
/// <para>
/// <b>Profile names the same way</b>, read with every list rather than kept on the savegame, so a
/// rename is on the next read. Archived profiles are named too: a savegame goes on following one.
/// </para>
/// </remarks>
internal static class SavegameReads
{
    /// <summary>
    /// Every savegame in the repo, each carrying its head snapshot and its open claim.
    /// </summary>
    /// <param name="archived">
    /// Which list this is. The two are disjoint - the saves page shows what the repo is using, the
    /// Archive shows what it has put away - and everything below is identical either way.
    /// </param>
    public static async Task<List<SavegameDto>> GetListAsync(
        ApplicationDbContext dbContext,
        RepoId repoId,
        CancellationToken cancellationToken,
        bool archived = false)
    {
        var rows = await dbContext.Savegames.GetRowsAsync(repoId, cancellationToken, archived);

        if (rows.Count == 0)
        {
            return [];
        }

        var heads = await dbContext.SavegameSnapshots.GetHeadSnapshotsAsync(
            repoId,
            rows.ToDictionary(x => x.Id, x => x.HeadSnapshot),
            cancellationToken);

        var checkouts = await dbContext.SavegameCheckouts.GetOpenCheckoutsAsync(repoId, cancellationToken);
        var totals = await dbContext.SavegameSnapshots.GetSnapshotTotalsAsync(repoId, cancellationToken);

        var names = await GetNamesAsync(
            dbContext,
            [.. heads.Select(x => x.CreatedBy), .. checkouts.Select(x => x.UserId)],
            cancellationToken);

        var profiles = await GetProfileNamesAsync(dbContext, repoId, rows.Select(x => x.ProfileId), cancellationToken);

        var headsBySavegame = heads.ToDictionary(x => x.SavegameId);
        var checkoutsBySavegame = checkouts.ToDictionary(x => x.SavegameId);

        return
        [
            .. rows.Select(row => new SavegameDto(
                row.Id.Value,
                repoId.Value,
                row.Name.Value,
                row.ProfileId?.Value,
                row.ProfileId is ProfileId profileId ? profiles.GetValueOrDefault(profileId) : null,
                row.Created.UtcDateTime,
                headsBySavegame.TryGetValue(row.Id, out var head) ? ToDto(repoId, head, names) : null,
                checkoutsBySavegame.TryGetValue(row.Id, out var checkout) ? ToDto(checkout, names) : null,
                row.ArchivedAt?.UtcDateTime,
                totals.GetValueOrDefault(row.Id).Count,
                totals.GetValueOrDefault(row.Id).Bytes,
                row.Version))
        ];
    }

    /// <summary>
    /// One savegame, in the same shape the list gives it. Takes the entity because every caller that
    /// wants one has just loaded it to change it.
    /// </summary>
    public static async Task<SavegameDto> DescribeAsync(
        ApplicationDbContext dbContext,
        Savegame savegame,
        CancellationToken cancellationToken)
    {
        var head = await dbContext.SavegameSnapshots.GetRowAsync(
            savegame.RepoId, savegame.Id, savegame.HeadSnapshot, cancellationToken);

        var checkout = await dbContext.SavegameCheckouts.GetOpenCheckoutAsync(
            savegame.RepoId, savegame.Id, cancellationToken);

        var userIds = new List<UserId>();
        if (head is not null)
        {
            userIds.Add(head.CreatedBy);
        }
        if (checkout is not null)
        {
            userIds.Add(checkout.UserId);
        }

        var totals = (await dbContext.SavegameSnapshots.GetSnapshotTotalsAsync(savegame.RepoId, cancellationToken, savegame.Id))
            .GetValueOrDefault(savegame.Id);

        var names = await GetNamesAsync(dbContext, userIds, cancellationToken);

        var profiles = await GetProfileNamesAsync(dbContext, savegame.RepoId, [savegame.ProfileId], cancellationToken);

        return new SavegameDto(
            savegame.Id.Value,
            savegame.RepoId.Value,
            savegame.Name.Value,
            savegame.ProfileId?.Value,
            savegame.ProfileId is ProfileId profileId ? profiles.GetValueOrDefault(profileId) : null,
            savegame.Created.UtcDateTime,
            head is null ? null : ToDto(savegame.RepoId, head, names),
            checkout is null ? null : ToDto(checkout, names),
            savegame.ArchivedAt?.UtcDateTime,
            totals.Count,
            totals.Bytes,
            savegame.Version);
    }

    public static async Task<List<SavegameSnapshotDto>> ToDtosAsync(
        ApplicationDbContext dbContext,
        RepoId repoId,
        IReadOnlyList<SavegameSnapshotRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var names = await GetNamesAsync(dbContext, rows.Select(x => x.CreatedBy), cancellationToken);

        return [.. rows.Select(row => ToDto(repoId, row, names))];
    }

    public static async Task<SavegameSnapshotDto> ToDtoAsync(
        ApplicationDbContext dbContext,
        RepoId repoId,
        SavegameSnapshotRow row,
        CancellationToken cancellationToken)
    {
        var dtos = await ToDtosAsync(dbContext, repoId, [row], cancellationToken);

        return dtos[0];
    }

    /// <summary>
    /// One snapshot as it stands in the database, for a caller that has just written it. Reading it
    /// back through <see cref="SavegameExtensions.GetRowAsync"/> would be a round trip to fetch the
    /// fields already in hand.
    /// </summary>
    public static async Task<SavegameSnapshotDto> ToDtoAsync(
        ApplicationDbContext dbContext,
        SavegameSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        return await ToDtoAsync(
            dbContext,
            snapshot.RepoId,
            new SavegameSnapshotRow(
                snapshot.SavegameId,
                snapshot.Number,
                snapshot.ProfileId,
                snapshot.ProfileRevision,
                snapshot.ContentHash,
                snapshot.SizeBytes,
                snapshot.Created,
                snapshot.CreatedBy,
                snapshot.Label,
                snapshot.Origin,
                snapshot.BaseSnapshot,
                snapshot.CheckoutId),
            cancellationToken);
    }

    public static async Task<List<SavegameCheckoutDto>> ToDtosAsync(
        ApplicationDbContext dbContext,
        IReadOnlyList<SavegameCheckout> checkouts,
        CancellationToken cancellationToken)
    {
        if (checkouts.Count == 0)
        {
            return [];
        }

        var names = await GetNamesAsync(dbContext, checkouts.Select(x => x.UserId), cancellationToken);

        return [.. checkouts.Select(checkout => ToDto(checkout, names))];
    }

    public static async Task<SavegameCheckoutDto> ToDtoAsync(
        ApplicationDbContext dbContext,
        SavegameCheckout checkout,
        CancellationToken cancellationToken)
    {
        var dtos = await ToDtosAsync(dbContext, [checkout], cancellationToken);

        return dtos[0];
    }


    private static Task<Dictionary<UserId, UserNameplate>> GetNamesAsync(
        ApplicationDbContext dbContext,
        IEnumerable<UserId> userIds,
        CancellationToken cancellationToken)
    {
        return dbContext.Users.GetNameplatesAsync([.. userIds.Distinct()], cancellationToken);
    }

    private static async Task<Dictionary<ProfileId, string>> GetProfileNamesAsync(
        ApplicationDbContext dbContext,
        RepoId repoId,
        IEnumerable<ProfileId?> profileIds,
        CancellationToken cancellationToken)
    {
        var summaries = await dbContext.Profiles.GetSummariesAsync(
            repoId, [.. profileIds.OfType<ProfileId>().Distinct()], cancellationToken);

        return summaries.ToDictionary(x => x.Key, x => x.Value.Name.Value);
    }

    private static SavegameSnapshotDto ToDto(RepoId repoId, SavegameSnapshotRow row, IReadOnlyDictionary<UserId, UserNameplate> names)
    {
        return new SavegameSnapshotDto(
            repoId.Value,
            row.SavegameId.Value,
            row.Number.Value,
            row.ProfileId?.Value,
            row.ProfileRevision?.Value,
            row.ContentHash,
            row.SizeBytes,
            row.Created.UtcDateTime,
            UserDto.Of(row.CreatedBy, names.TryGetValue(row.CreatedBy, out var name) ? name : null),
            row.Label,
            row.Origin,
            row.BaseSnapshot?.Value,
            row.CheckoutId?.Value,
            [.. row.Details.Select(x => new SavegameDetailDto(x.Key, x.Label, x.Kind, x.Value))],
            row.DeletionScheduledFor,
            row.DeletionReason);
    }

    private static SavegameCheckoutDto ToDto(SavegameCheckout checkout, IReadOnlyDictionary<UserId, UserNameplate> names)
    {
        return SavegameCheckoutDto.FromModel(
            checkout,
            UserDto.Of(checkout.UserId, names.TryGetValue(checkout.UserId, out var name) ? name : null));
    }
}

/// <summary>
/// Turns what a client's adapter said into what the snapshot stores. The server looks only at each
/// value's form - see <see cref="SavegameDetail"/> - and otherwise drops the empties and keeps the
/// order sent.
/// </summary>
internal static class SavegameDetails
{
    /// <summary>
    /// Bounded because a request body is not a place to accept an unbounded list, and because
    /// anything past this is not something a person is reading off a row.
    /// </summary>
    private const int _maximum = 24;

    /// <returns>The problem with the first detail whose value is not in its kind's form, or null.</returns>
    public static CustomProblemDetails? Check(IEnumerable<SavegameDetailDto>? details)
    {
        var invalid = Sent(details).FirstOrDefault(x => SavegameDetailValues.IsValid(x.Kind, x.Value.Trim()) is false);

        return invalid is null
            ? null
            : Problems.InvalidRequest($"Savegame detail '{invalid.Key}' has '{invalid.Value}', which is not a {invalid.Kind} value.");
    }

    public static IEnumerable<SavegameDetail> From(IEnumerable<SavegameDetailDto>? details)
    {
        return Sent(details)
            // The order the adapter sent them in is the order it wanted them read.
            .Select((x, index) => new SavegameDetail(x.Key.Trim(), x.Label.Trim(), x.Kind, x.Value.Trim(), index))
            .DistinctBy(x => x.Key)
            .Take(_maximum);
    }

    private static IEnumerable<SavegameDetailDto> Sent(IEnumerable<SavegameDetailDto>? details)
        => (details ?? []).Where(x => string.IsNullOrWhiteSpace(x.Key) is false && string.IsNullOrWhiteSpace(x.Value) is false);
}
