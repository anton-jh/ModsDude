using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Retention;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Persistence.Extensions.EntityExtensions;

/// <summary>
/// Everything that reads a profile's history, or the mod list of one revision of it.
/// </summary>
/// <remarks>
/// All of it projects rather than materializes. A <see cref="ProfileRevision"/> entity carries its
/// pins as an owned collection, which EF always loads with it - so loading one revision of a
/// two-thousand-mod profile reads two thousand rows whether or not anything wanted them, and
/// loading a history reads that again per revision. Nothing here loads a revision entity; the only
/// one that is ever materialized is a new one, on its way in.
/// </remarks>
public static class ProfileRevisionExtensions
{
    /// <summary>What a revision pins, untracked.</summary>
    public static Task<List<ProfileModPin>> GetPinsAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId, RevisionNumber number,
        CancellationToken cancellationToken)
    {
        return dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId && x.Number == number)
            .SelectMany(x => x.Pins)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Which mods a revision pins, and nothing else about them.</summary>
    public static async Task<HashSet<ModId>> GetPinnedModIdsAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId, RevisionNumber number,
        CancellationToken cancellationToken)
    {
        var rows = await dbSet
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId && x.Number == number)
            .SelectMany(x => x.Pins)
            .Select(x => x.ModId)
            .ToListAsync(cancellationToken);

        return [.. rows];
    }

    /// <summary>
    /// The same set with what sync needs of each version: it works from a profile's pins rather than
    /// from the repo's mod list, and without these here every sync would have to pull the unpaged mod
    /// list to resolve them.
    /// </summary>
    public static Task<List<ProfileModPinRow>> GetPinRowsAsync(
        this DbSet<ProfileRevision> dbSet,
        DbSet<ModVersion> versions,
        RepoId repoId, ProfileId profileId, RevisionNumber number,
        CancellationToken cancellationToken)
    {
        return dbSet
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId && x.Number == number)
            .SelectMany(x => x.Pins)
            .Join(
                versions.Where(x => x.RepoId == repoId),
                pin => new { pin.ModId, pin.VersionId },
                version => new { version.ModId, VersionId = version.Id },
                (pin, version) => new { Pin = pin, Version = version })
            .OrderBy(x => x.Pin.ModId)
            .Select(x => new ProfileModPinRow(
                x.Pin.ModId,
                x.Pin.VersionId,
                x.Version.FileName,
                x.Version.ContentHash,
                x.Version.SizeBytes,
                x.Pin.Locked,
                x.Pin.Added))
            .ToListAsync(cancellationToken);
    }

    public static Task<bool> ExistsAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId, RevisionNumber number,
        CancellationToken cancellationToken)
    {
        return dbSet.AnyAsync(x => x.RepoId == repoId && x.ProfileId == profileId && x.Number == number, cancellationToken);
    }

    /// <summary>
    /// A profile's history without its mod lists, newest first, starting just below
    /// <paramref name="before"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Ordered and windowed before it is projected</b>, and that order matters. A provider cannot
    /// see through a constructor-bound record: ordering by a member of the projection asks it to map
    /// <c>new ProfileRevisionRow(...).Number</c> back to a column, which it refuses outright. Sorting
    /// the entities and projecting the page is the same query and translates.
    /// </para>
    /// <para>
    /// The keyset comparison is raw SQL, because <see cref="RevisionNumber"/> is a value object and
    /// the provider translates ordering by one but not <c>&lt;</c>. Everything else composes on top.
    /// </para>
    /// </remarks>
    /// <param name="before">The oldest revision of the previous page, or <c>null</c> for the newest.</param>
    public static async Task<KeysetPage<ProfileRevisionRow>> GetHistoryAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId,
        RevisionNumber? before, int limit,
        CancellationToken cancellationToken)
    {
        var source = before is RevisionNumber bound
            ? dbSet.FromSql($"""SELECT * FROM "ProfileRevisions" WHERE "Number" < {bound.Value}""")
            : dbSet;

        var rows = await source
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId)
            .OrderByDescending(x => x.Number)
            .Take(limit + 1)
            .Select(x => new ProfileRevisionRow(
                x.Number,
                x.Created,
                x.CreatedBy,
                x.Label,
                x.Origin,
                x.SourceProfileId,
                x.SourceRevision,
                x.ModCount,
                x.Changes.Added,
                x.Changes.Changed,
                x.Changes.Removed)
            {
                DeletionScheduledFor = x.DeletionScheduledFor,
                DeletionReason = x.DeletionReason
            })
            .ToListAsync(cancellationToken);

        return KeysetPage<ProfileRevisionRow>.From(rows, limit);
    }

    /// <summary>One revision's entry, or <c>null</c> where the profile has no such revision.</summary>
    public static Task<ProfileRevisionRow?> GetRowAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId, RevisionNumber number,
        CancellationToken cancellationToken)
    {
        return dbSet
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId && x.Number == number)
            .Select(x => new ProfileRevisionRow(
                x.Number,
                x.Created,
                x.CreatedBy,
                x.Label,
                x.Origin,
                x.SourceProfileId,
                x.SourceRevision,
                x.ModCount,
                x.Changes.Added,
                x.Changes.Changed,
                x.Changes.Removed)
            {
                DeletionScheduledFor = x.DeletionScheduledFor,
                DeletionReason = x.DeletionReason
            })
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Whether any revision of any profile in the repo pins this exact version. Deleting one that is
    /// pinned would silently drop a mod out of somebody's profile - or rewrite what an old revision
    /// says was installed - so the delete endpoints refuse instead, and the
    /// pin foreign key is Restrict so the database refuses too.
    /// </summary>
    /// <remarks>
    /// History is what makes this strict. A version any profile has <em>ever</em> pinned stays
    /// pinned by the revision that pinned it, so in practice a version that has been used is a
    /// version that cannot be deleted. That is the price of an old revision still meaning something.
    /// </remarks>
    public static Task<bool> IsVersionPinnedAsync(this DbSet<ProfileRevision> dbSet, RepoId repoId, ModId modId, ModVersionId modVersionId, CancellationToken cancellationToken)
    {
        return dbSet
            .Where(x => x.RepoId == repoId)
            .SelectMany(x => x.Pins)
            .AnyAsync(x => x.ModId == modId && x.VersionId == modVersionId, cancellationToken);
    }

    /// <inheritdoc cref="IsVersionPinnedAsync"/>
    public static Task<bool> IsModPinnedAsync(this DbSet<ProfileRevision> dbSet, RepoId repoId, ModId modId, CancellationToken cancellationToken)
    {
        return dbSet
            .Where(x => x.RepoId == repoId)
            .SelectMany(x => x.Pins)
            .AnyAsync(x => x.ModId == modId, cancellationToken);
    }

    /// <summary>
    /// Drops revisions of one profile, rows and all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Leaves a gap, and that is the point.</b> Revision numbers exist to be said out loud;
    /// renumbering would make yesterday's sentence point at a different list. Savegame snapshot
    /// numbers already work this way, and for the same reason.
    /// </para>
    /// <para>
    /// <c>ExecuteDelete</c> rather than loading the entities: a revision's dependencies are an owned
    /// collection, so materializing fifty of a two-thousand-mod profile's revisions to delete them
    /// would read a hundred thousand rows first. The owned rows go with the principal in the
    /// database, which is where the cascade belongs.
    /// </para>
    /// </remarks>
    public static Task<int> DeleteRevisionsAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId,
        IReadOnlyCollection<RevisionNumber> numbers,
        CancellationToken cancellationToken)
    {
        if (numbers.Count == 0)
        {
            return Task.FromResult(0);
        }

        return dbSet
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId && numbers.Contains(x.Number))
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Which of the named revisions the profile actually has.</summary>
    public static async Task<HashSet<RevisionNumber>> GetExistingAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ProfileId profileId, IReadOnlyCollection<RevisionNumber> numbers,
        CancellationToken cancellationToken)
    {
        var rows = await dbSet
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId && numbers.Contains(x.Number))
            .Select(x => x.Number)
            .ToListAsync(cancellationToken);

        return [.. rows];
    }

    /// <summary>
    /// Which revisions of which profiles pin a mod, so a refused delete can say what is holding it
    /// rather than only that something is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every revision, not only the head ones.</b> That is what the foreign key enforces and
    /// therefore what the user has to act on: a version pinned once, five hundred revisions ago, is
    /// as undeletable as one pinned now. Saying "profile X" without saying which revisions would
    /// send somebody to a history page with nothing to look for.
    /// </para>
    /// <para>
    /// Bounded, because a repo's pin rows are its profile count times its revision count
    /// times its profile sizes. The caller is drawing a list somebody reads, so the cap is generous
    /// enough to be the whole answer in every ordinary case and the response says when it was not.
    /// </para>
    /// </remarks>
    /// <param name="modVersionId">
    /// One version, or null for the whole mod - the two things that can be deleted, and the same
    /// query either way.
    /// </param>
    public static async Task<List<ProfileRevisionDependency>> GetDependentRevisionsAsync(
        this DbSet<ProfileRevision> dbSet,
        RepoId repoId, ModId modId, ModVersionId? modVersionId,
        int take,
        CancellationToken cancellationToken)
    {
        var rows = await dbSet
            .Where(x => x.RepoId == repoId)
            .SelectMany(
                x => x.Pins,
                (revision, pin) => new
                {
                    revision.ProfileId,
                    revision.Number,
                    pin.ModId,
                    pin.VersionId
                })
            .Where(x => x.ModId == modId && (modVersionId == null || x.VersionId == modVersionId))
            .OrderBy(x => x.ProfileId).ThenBy(x => x.Number)
            .Take(take)
            .ToListAsync(cancellationToken);

        return [.. rows.Select(x => new ProfileRevisionDependency(x.ProfileId, x.Number, x.VersionId))];
    }

    /// <summary>
    /// Which savegame snapshots were played on a profile revision. The other half of what stops a
    /// revision being deleted, and the only one the user can do anything about.
    /// </summary>
    public static async Task<List<SavegameRevisionDependency>> GetDependentSavegameSnapshotsAsync(
        this DbSet<Domain.Savegames.SavegameSnapshot> dbSet,
        RepoId repoId, ProfileId profileId, IReadOnlyCollection<RevisionNumber> revisions,
        CancellationToken cancellationToken)
    {
        // Widened to the column's own nullability rather than unwrapping the column to the
        // parameter's, because a null revision is a snapshot of a savegame that follows no mod list -
        // it matches nothing here, and the list holding no null is what says so. Unwrapping instead
        // would put a Nullable.Value in the predicate for the provider to make sense of.
        var wanted = revisions.Select(x => (RevisionNumber?)x).ToList();

        var rows = await dbSet
            .Where(x => x.RepoId == repoId
                && x.ProfileId == profileId
                && wanted.Contains(x.ProfileRevision))
            .OrderBy(x => x.SavegameId).ThenBy(x => x.Number)
            .Select(x => new { x.SavegameId, x.Number, x.ProfileRevision })
            .ToListAsync(cancellationToken);

        // The revision is never null in these rows - the predicate matched it against a list of real
        // ones - so the dependency says so rather than passing the nullability on to every caller
        // that has to name a number in a refusal.
        return [.. rows.Select(x => new SavegameRevisionDependency(x.SavegameId, x.Number, x.ProfileRevision!.Value))];
    }

    /// <summary>
    /// How many of the repo's profiles pin each version, split by whether the pin is in the profile's
    /// newest revision or in an older one, for the versions at least one of them pins.
    /// Ordered by <c>(ModId, VersionId)</c> and read by keyset, because a repo's pin rows are its
    /// profile count times its revision count times its profile sizes - thousands of mods each - and
    /// nothing that renders a catalog may issue a query without a bound.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sparse on purpose. The rows that are missing are the answer "no profile pins this", so the
    /// result is proportional to what is actually used rather than to the size of the catalog.
    /// </para>
    /// <para>
    /// <b>Two counts, because they answer two questions.</b> <see cref="ModVersionUsage.CurrentProfileCount"/>
    /// is the profiles whose <em>newest</em> revision pins the version - what people are running now.
    /// <see cref="ModVersionUsage.PastProfileCount"/> is the profiles with an <em>older</em> revision
    /// that pins it, whether or not the newest still does, so a profile that has held a version all
    /// along is in both. Neither is a count of revisions: a profile that pinned a version in ten
    /// older revisions counts once.
    /// </para>
    /// <para>
    /// A version is unused when both are zero, and only then. A version an older revision holds is a
    /// version the foreign key will not let go of, so reporting it as unused would offer a delete that
    /// is certain to be refused.
    /// </para>
    /// <para>
    /// Raw SQL, because the keyset is a row comparison on two value-object columns, which the
    /// provider does not translate.
    /// </para>
    /// </remarks>
    /// <param name="after">The last version of the previous page, or <c>null</c> for the first.</param>
    public static async Task<KeysetPage<ModVersionUsage>> GetModUsageAsync(
        this DatabaseFacade database,
        RepoId repoId,
        (ModId ModId, ModVersionId VersionId)? after,
        int limit,
        CancellationToken cancellationToken)
    {
        var isFirst = after is null;
        var afterModId = after?.ModId.Value ?? "";
        var afterVersionId = after?.VersionId.Value ?? "";

        var rows = await database
            .SqlQuery<ModUsageRow>($"""
                SELECT pin."ModId",
                       pin."ModVersionId",
                       (COUNT(DISTINCT pin."ProfileId") FILTER (WHERE pin."RevisionNumber" = profile."HeadRevision"))::int AS "CurrentProfileCount",
                       (COUNT(DISTINCT pin."ProfileId") FILTER (WHERE pin."RevisionNumber" <> profile."HeadRevision"))::int AS "PastProfileCount"
                FROM "ProfileModPin" AS pin
                JOIN "Profiles" AS profile ON profile."RepoId" = pin."RepoId" AND profile."Id" = pin."ProfileId"
                WHERE pin."RepoId" = {repoId.Value}
                  AND ({isFirst} OR (pin."ModId", pin."ModVersionId") > ({afterModId}, {afterVersionId}))
                GROUP BY pin."ModId", pin."ModVersionId"
                ORDER BY pin."ModId", pin."ModVersionId"
                LIMIT {limit + 1}
                """)
            .ToListAsync(cancellationToken);

        return KeysetPage<ModVersionUsage>.From(
            [.. rows.Select(x => new ModVersionUsage(new ModId(x.ModId), new ModVersionId(x.ModVersionId), x.CurrentProfileCount, x.PastProfileCount))],
            limit);
    }


    private sealed class ModUsageRow
    {
        public string ModId { get; set; } = "";
        public string ModVersionId { get; set; } = "";
        public int CurrentProfileCount { get; set; }
        public int PastProfileCount { get; set; }
    }
}


/// <summary>One mod as a revision pins it, with the content hash sync needs to fetch the file.</summary>
public record ProfileModPinRow(ModId ModId, ModVersionId VersionId, string FileName, string ContentHash, long SizeBytes, bool Locked, DateTimeOffset Added);


/// <summary>
/// One revision as a history renders it: everything on its own row, and none of its mod list.
/// </summary>
/// <remarks>
/// The counts are read rather than derived. They were recorded when the revision was written, which
/// is what lets a page of fifty of these be fifty rows instead of fifty snapshot comparisons.
/// </remarks>
public record ProfileRevisionRow(
    RevisionNumber Number,
    DateTimeOffset Created,
    UserId CreatedBy,
    string? Label,
    ProfileRevisionOrigin Origin,
    ProfileId? SourceProfileId,
    RevisionNumber? SourceRevision,
    int ModCount,
    int Added,
    int Changed,
    int Removed)
{
    /// <summary>When retention will delete this revision, or <c>null</c> where it is not scheduled.</summary>
    public DateOnly? DeletionScheduledFor { get; init; }

    /// <inheritdoc cref="ProfileRevision.DeletionReason"/>
    public DeletionReason? DeletionReason { get; init; }
}


/// <summary>
/// One registered version and how many of its repo's profiles pin it, in their newest revision and in an
/// older one. Counts rather than the profiles themselves: the row is read for a whole catalog at once,
/// and what the Mods page needs of it is the numbers, and whether both are zero.
/// </summary>
public record ModVersionUsage(ModId ModId, ModVersionId VersionId, int CurrentProfileCount, int PastProfileCount);


/// <summary>One revision that pins a mod, and which version of it.</summary>
public record ProfileRevisionDependency(ProfileId ProfileId, RevisionNumber Revision, ModVersionId VersionId);

/// <summary>One savegame snapshot that was played on a profile revision.</summary>
public record SavegameRevisionDependency(
    Domain.Savegames.SavegameId SavegameId,
    Domain.Savegames.SavegameSnapshotNumber Number,
    RevisionNumber Revision);
