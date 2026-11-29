using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Retention;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Domain.Storage;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Persistence.Extensions.EntityExtensions;

/// <summary>
/// Everything that reads a savegame, its claims, or the blob addresses its snapshots refer to.
/// </summary>
/// <remarks>
/// The reads that answer a question project rather than materialize, for the reason
/// <see cref="ProfileRevisionExtensions"/> gives: a savegame's history is unbounded and its rows are
/// wanted a field at a time. Entities are loaded only where something is going to change one - a
/// savegame whose head is about to move, a claim that is about to end.
/// </remarks>
public static class SavegameExtensions
{
    public static object[] GetKey(this Savegame savegame)
    {
        return [savegame.RepoId, savegame.Id];
    }

    public static object[] GetKey(RepoId repoId, SavegameId savegameId)
    {
        return [repoId, savegameId];
    }

    /// <summary>
    /// The savegame row itself - name, which profile it follows, and which snapshot is its head. Its
    /// snapshots are not here and cannot be reached from here; see <see cref="Savegame"/> for why the
    /// navigation does not exist.
    /// </summary>
    public static ValueTask<Savegame?> GetAsync(this DbSet<Savegame> dbSet, RepoId repoId, SavegameId savegameId, CancellationToken cancellationToken)
    {
        return dbSet.FindAsync(GetKey(repoId, savegameId), cancellationToken);
    }

    /// <summary>
    /// Whether a live savegame already answers to this name. Archived ones are ignored - they gave
    /// up their names when they were archived.
    /// </summary>
    public static Task<bool> CheckNameIsTaken(this DbSet<Savegame> dbSet, RepoId repoId, SavegameName name, CancellationToken cancellationToken)
    {
        return dbSet.AnyAsync(x => x.RepoId == repoId && x.ArchivedAt == null && x.Name == name, cancellationToken);
    }

    /// <inheritdoc cref="CheckNameIsTaken(DbSet{Savegame}, RepoId, SavegameName, CancellationToken)"/>
    public static Task<bool> CheckNameIsTaken(this DbSet<Savegame> dbSet, RepoId repoId, SavegameId except, SavegameName name, CancellationToken cancellationToken)
    {
        return dbSet.AnyAsync(x => x.RepoId == repoId && x.ArchivedAt == null && x.Id != except && x.Name == name, cancellationToken);
    }

    /// <summary>
    /// Every savegame in the repo, as a list renders one - and none of what hangs off it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The head snapshot and the open claim are two further reads over the whole repo -
    /// <see cref="GetHeadSnapshotsAsync"/> and <see cref="GetOpenCheckoutsAsync"/> - rather than a
    /// join here or a follow-up per row. A repo's savegame list then costs a fixed number of
    /// queries whether it holds three saves or fifty, which is the only property that matters: the
    /// per-row shape is the one that quietly turns a page into a hundred round trips.
    /// </para>
    /// <para>
    /// Ordered by name, because that is what the list is read by and the database is the only place
    /// the order can be settled once for every caller.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The names of a handful of savegames at once, for a refusal that has to name what is holding
    /// something rather than counting it.
    /// </summary>
    public static async Task<Dictionary<SavegameId, SavegameName>> GetNamesAsync(
        this DbSet<Savegame> dbSet,
        RepoId repoId, IReadOnlyCollection<SavegameId> savegameIds,
        CancellationToken cancellationToken)
    {
        if (savegameIds.Count == 0)
        {
            return [];
        }

        var rows = await dbSet
            .Where(x => x.RepoId == repoId && savegameIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Name })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(x => x.Id, x => x.Name);
    }

    /// <param name="archived">
    /// Which list this is. The two are disjoint and never merged: the saves page shows what the repo
    /// is using and the archive shows what it has put away, and a flag on a row that mixed them
    /// would make every caller responsible for filtering something it did not ask for.
    /// </param>
    public static Task<List<SavegameRow>> GetRowsAsync(
        this DbSet<Savegame> dbSet,
        RepoId repoId,
        CancellationToken cancellationToken,
        bool archived = false)
    {
        return dbSet
            .Where(x => x.RepoId == repoId && (x.ArchivedAt != null) == archived)
            // Archived ones lead with when they were put away, because several may share a name and
            // that is the only thing telling them apart.
            .OrderBy(x => archived ? x.ArchivedAt : null)
            .ThenBy(x => x.Name)
            .Select(x => new SavegameRow(x.Id, x.Name, x.ProfileId, x.Created, x.HeadSnapshot, x.ArchivedAt, x.Version))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The savegame's open claim, or <c>null</c> where nobody holds it. Tracked, because every caller
    /// that asks is about to end it, renew it, or take it over.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is at most one, and that is a database fact rather than an assumption this query has to
    /// defend: a filtered unique index permits one row per savegame with no <c>EndedAt</c> - see
    /// <see cref="EntityTypeConfigurations.SavegameCheckoutEntityTypeConfiguration"/>.
    /// </para>
    /// <para>
    /// The predicate tests the column rather than <see cref="SavegameCheckout.IsOpen"/>, which is
    /// computed and has nothing for a provider to translate. It is also what makes the query match
    /// the index's filter, so the open row is found without reading the history behind it.
    /// </para>
    /// <para>
    /// Open is not the same as held. A claim taken on Friday is still the open row on Monday; whether
    /// it reads as held or ended is <see cref="SavegameCheckout.Status"/>'s answer, which needs
    /// a clock this query does not have.
    /// </para>
    /// </remarks>
    public static Task<SavegameCheckout?> GetOpenCheckoutAsync(
        this DbSet<SavegameCheckout> dbSet,
        RepoId repoId, SavegameId savegameId,
        CancellationToken cancellationToken)
    {
        return dbSet
            .FirstOrDefaultAsync(x => x.RepoId == repoId && x.SavegameId == savegameId && x.EndedAt == null, cancellationToken);
    }

    /// <summary>The claim <paramref name="userId"/> took on the savegame most recently, open or ended.</summary>
    public static Task<SavegameCheckout?> GetLatestCheckoutOfAsync(
        this DbSet<SavegameCheckout> dbSet,
        RepoId repoId, SavegameId savegameId, UserId userId,
        CancellationToken cancellationToken)
    {
        return dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.SavegameId == savegameId && x.UserId == userId)
            .OrderByDescending(x => x.TakenAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Every open claim in the repo, one per savegame that has one. What the savegame list joins to
    /// its rows, in one read rather than one per row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Materialized rather than projected, and the one read here that is. A claim is six columns
    /// with nothing hanging off it, and <see cref="SavegameCheckout.GetStatus"/> - the thing every
    /// caller actually wants - is a method on the entity. Projecting would mean re-deriving that
    /// rule in the mapping, where it could drift away from the domain's.
    /// </para>
    /// <para>
    /// Untracked, unlike <see cref="GetOpenCheckoutAsync"/>: nothing that reads a list is about to
    /// change one, and tracking a repo's worth of claims to render them would put them all in the
    /// change tracker to be scanned on the next commit.
    /// </para>
    /// </remarks>
    public static Task<List<SavegameCheckout>> GetOpenCheckoutsAsync(
        this DbSet<SavegameCheckout> dbSet,
        RepoId repoId,
        CancellationToken cancellationToken)
    {
        return dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.EndedAt == null)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The open claims that hold revisions of a profile - one row per claim, naming the profile and
    /// the lowest revision it holds. Every revision at or above that one is held; see
    /// <see cref="SavegameCheckout.HoldsFromRevision"/>.
    /// </summary>
    /// <param name="only">One profile, or <c>null</c> for every profile in the repo.</param>
    /// <remarks>
    /// Joined to the savegame for its profile rather than recording the profile on the claim: nothing
    /// moves a save between profiles, so the savegame's is the claim's, and one place saying it cannot
    /// disagree with another.
    /// </remarks>
    public static async Task<List<CheckoutRevisionHold>> GetCheckoutRevisionHoldsAsync(
        this DbSet<SavegameCheckout> dbSet,
        DbSet<Savegame> savegames,
        RepoId repoId, ProfileId? only,
        CancellationToken cancellationToken)
    {
        var rows = await dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.EndedAt == null && x.HoldsFromRevision != null)
            .Join(
                savegames.Where(x => x.RepoId == repoId && x.ProfileId != null),
                x => x.SavegameId,
                x => x.Id,
                (checkout, savegame) => new
                {
                    savegame.ProfileId,
                    checkout.SavegameId,
                    checkout.UserId,
                    checkout.TakenAt,
                    checkout.HoldsFromRevision
                })
            .Where(x => only == null || x.ProfileId == only)
            .ToListAsync(cancellationToken);

        return [.. rows.Select(x => new CheckoutRevisionHold(x.ProfileId!.Value, x.SavegameId, x.UserId, x.TakenAt, x.HoldsFromRevision!.Value))];
    }

    /// <summary>
    /// One savegame's claims, newest first, starting just below <paramref name="before"/> - the other
    /// half of the timeline a savegame's detail pane renders.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ordered by <see cref="SavegameCheckout.TakenAt"/> rather than by when a claim ended, because
    /// the open row has no end and would sort either first or last depending on the provider's
    /// opinion of nulls. Taking is the event a reader is looking for anyway. The id breaks ties
    /// between claims taken at the same moment, so the keyset never skips or repeats one.
    /// </para>
    /// <para>
    /// The keyset comparison is raw SQL, because the id is a value object and the provider does not
    /// translate a row comparison on one. Everything else composes on top.
    /// </para>
    /// </remarks>
    /// <param name="before">The oldest claim of the previous page, or <c>null</c> for the newest.</param>
    public static async Task<KeysetPage<SavegameCheckout>> GetHistoryAsync(
        this DbSet<SavegameCheckout> dbSet,
        RepoId repoId, SavegameId savegameId,
        (DateTimeOffset TakenAt, SavegameCheckoutId Id)? before, int limit,
        CancellationToken cancellationToken)
    {
        var source = before is { } bound
            ? dbSet.FromSql($"""SELECT * FROM "SavegameCheckouts" WHERE ("TakenAt", "Id") < ({bound.TakenAt}, {bound.Id.Value})""")
            : dbSet;

        var rows = await source
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.SavegameId == savegameId)
            .OrderByDescending(x => x.TakenAt)
            .ThenByDescending(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        return KeysetPage<SavegameCheckout>.From(rows, limit);
    }

    /// <summary>
    /// One savegame's history without its blobs, newest first, starting just below
    /// <paramref name="before"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Ordered and windowed before it is projected</b>, for the reason
    /// <see cref="ProfileRevisionExtensions.GetHistoryAsync"/> gives: a provider cannot see through
    /// a constructor-bound record, so ordering by a member of the projection has nowhere to go.
    /// </para>
    /// <para>
    /// The keyset comparison is raw SQL, because <see cref="SavegameSnapshotNumber"/> is a value
    /// object and the provider translates ordering by one but not <c>&lt;</c>.
    /// </para>
    /// </remarks>
    /// <param name="before">The oldest snapshot of the previous page, or <c>null</c> for the newest.</param>
    public static async Task<KeysetPage<SavegameSnapshotRow>> GetHistoryAsync(
        this DbSet<SavegameSnapshot> dbSet,
        RepoId repoId, SavegameId savegameId,
        SavegameSnapshotNumber? before, int limit,
        CancellationToken cancellationToken)
    {
        var source = before is SavegameSnapshotNumber bound
            ? dbSet.FromSql($"""SELECT * FROM "SavegameSnapshots" WHERE "Number" < {bound.Value}""")
            : dbSet;

        var rows = await source
            // Owned entities cannot be tracked without the owner they hang off, and Details is
            // projected out of a row that deliberately never materializes a snapshot.
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.SavegameId == savegameId)
            .OrderByDescending(x => x.Number)
            .Take(limit + 1)
            .Select(x => new SavegameSnapshotRow(
                x.SavegameId,
                x.Number,
                x.ProfileId,
                x.ProfileRevision,
                x.ContentHash,
                x.SizeBytes,
                x.Created,
                x.CreatedBy,
                x.Label,
                x.Origin,
                x.BaseSnapshot,
                x.CheckoutId)
            {
                Details = x.Details.OrderBy(y => y.Position).ToList(),
                DeletionScheduledFor = x.DeletionScheduledFor,
                DeletionReason = x.DeletionReason
            })
            .ToListAsync(cancellationToken);

        return KeysetPage<SavegameSnapshotRow>.From(rows, limit);
    }

    /// <summary>One snapshot's entry, or <c>null</c> where the savegame has no such snapshot.</summary>
    public static Task<SavegameSnapshotRow?> GetRowAsync(
        this DbSet<SavegameSnapshot> dbSet,
        RepoId repoId, SavegameId savegameId, SavegameSnapshotNumber number,
        CancellationToken cancellationToken)
    {
        return dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && x.SavegameId == savegameId && x.Number == number)
            .Select(x => new SavegameSnapshotRow(
                x.SavegameId,
                x.Number,
                x.ProfileId,
                x.ProfileRevision,
                x.ContentHash,
                x.SizeBytes,
                x.Created,
                x.CreatedBy,
                x.Label,
                x.Origin,
                x.BaseSnapshot,
                x.CheckoutId)
            {
                Details = x.Details.OrderBy(y => y.Position).ToList(),
                DeletionScheduledFor = x.DeletionScheduledFor,
                DeletionReason = x.DeletionReason
            })
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// How many snapshots each savegame has, and how many bytes storage holds for them - the repo's, or
    /// one savegame's. A savegame with no snapshot is absent, which is the answer "nothing stored".
    /// </summary>
    /// <remarks>
    /// <b>Bytes are counted per blob, not per snapshot.</b> A snapshot's blob is addressed by
    /// <c>(repo, savegame, content hash)</c>, so snapshots with the same hash are one blob: a restore
    /// copies an old snapshot forward under the hash it already had, and a check-in that changed nothing
    /// is free. Summing every snapshot's size would charge that blob once per snapshot pointing at it,
    /// which is not what storage holds and not what pruning would free.
    /// </remarks>
    public static async Task<Dictionary<SavegameId, SavegameSnapshotTotals>> GetSnapshotTotalsAsync(
        this DbSet<SavegameSnapshot> dbSet,
        RepoId repoId,
        CancellationToken cancellationToken,
        SavegameId? savegameId = null)
    {
        // One row per blob, with how many snapshots point at it. Grouped twice - by blob, then by
        // savegame - because a provider cannot nest a distinct sum of a second column; the second pass is
        // over a row per blob, which retention keeps to a handful per savegame.
        var blobs = await dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && (savegameId == null || x.SavegameId == savegameId))
            .GroupBy(x => new { x.SavegameId, x.ContentHash })
            .Select(x => new { x.Key.SavegameId, Snapshots = x.Count(), Bytes = x.Max(snapshot => snapshot.SizeBytes) })
            .ToListAsync(cancellationToken);

        return blobs
            .GroupBy(x => x.SavegameId)
            .ToDictionary(x => x.Key, x => new SavegameSnapshotTotals(x.Sum(blob => blob.Snapshots), x.Sum(blob => blob.Bytes)));
    }

    /// <summary>
    /// The head snapshot of each of several savegames at once, for a list that carries its heads
    /// inline.
    /// </summary>
    /// <param name="heads">
    /// What each savegame says its head is - <see cref="SavegameRow.HeadSnapshot"/>, read in the same
    /// request. The head is asked for by number rather than found by maximum because the savegame
    /// row is the authority on which snapshot is current, and a maximum would only agree with it by
    /// coincidence of how pruning happens to work.
    /// </param>
    /// <remarks>
    /// <b>The predicate is the cross product of the two sets and the pairing is done afterwards.</b>
    /// A provider cannot translate a membership test on a tuple of two value objects, so asking for
    /// exactly these <c>(savegame, number)</c> pairs in SQL would mean an OR-chain the length of the
    /// repo. Fetching every snapshot whose savegame is in the list and whose number is one of the
    /// head numbers over-reads by a bounded amount - retention keeps a savegame to a handful of
    /// snapshots - and the exact pairing is a dictionary lookup once the rows are here.
    /// </remarks>
    public static async Task<List<SavegameSnapshotRow>> GetHeadSnapshotsAsync(
        this DbSet<SavegameSnapshot> dbSet,
        RepoId repoId,
        IReadOnlyDictionary<SavegameId, SavegameSnapshotNumber> heads,
        CancellationToken cancellationToken)
    {
        if (heads.Count == 0)
        {
            return [];
        }

        var savegameIds = heads.Keys.ToList();
        var numbers = heads.Values.Distinct().ToList();

        var rows = await dbSet
            .AsNoTracking()
            .Where(x => x.RepoId == repoId && savegameIds.Contains(x.SavegameId) && numbers.Contains(x.Number))
            .Select(x => new SavegameSnapshotRow(
                x.SavegameId,
                x.Number,
                x.ProfileId,
                x.ProfileRevision,
                x.ContentHash,
                x.SizeBytes,
                x.Created,
                x.CreatedBy,
                x.Label,
                x.Origin,
                x.BaseSnapshot,
                x.CheckoutId)
            {
                Details = x.Details.OrderBy(y => y.Position).ToList(),
                DeletionScheduledFor = x.DeletionScheduledFor,
                DeletionReason = x.DeletionReason
            })
            .ToListAsync(cancellationToken);

        return [.. rows.Where(x => heads[x.SavegameId] == x.Number)];
    }

    /// <summary>
    /// The bytes of every distinct blob address, per repo. Snapshots sharing an address share one blob,
    /// so it counts once.
    /// </summary>
    public static async Task<Dictionary<RepoId, long>> GetRegisteredBytesPerRepoAsync(
        this DbSet<SavegameSnapshot> dbSet,
        CancellationToken cancellationToken)
    {
        var addresses = await dbSet
            .AsNoTracking()
            .GroupBy(x => new { x.RepoId, x.SavegameId, x.ContentHash })
            .Select(x => new { x.Key.RepoId, Bytes = x.Max(y => y.SizeBytes) })
            .ToListAsync(cancellationToken);

        return addresses
            .GroupBy(x => x.RepoId)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.Bytes));
    }

    /// <summary>
    /// The bytes of the snapshots scheduled for deletion, per repo. A snapshot sharing its blob with one
    /// that is kept frees nothing, so this is an upper bound on what deletion reclaims.
    /// </summary>
    public static async Task<Dictionary<RepoId, long>> GetScheduledForDeletionBytesPerRepoAsync(
        this DbSet<SavegameSnapshot> dbSet,
        CancellationToken cancellationToken)
    {
        var rows = await dbSet
            .AsNoTracking()
            .Where(x => x.DeletionScheduledFor != null)
            .GroupBy(x => x.RepoId)
            .Select(x => new { RepoId = x.Key, Bytes = x.Sum(y => y.SizeBytes) })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(x => x.RepoId, x => x.Bytes);
    }

    /// <summary>
    /// Drops the named snapshots of one savegame.
    /// </summary>
    /// <remarks>
    /// Rows only. Each deleted row queues its blob through the database's delete trigger, and the
    /// deletion run deletes it once no other snapshot refers to it; see <see cref="BlobDeletionCandidate"/>.
    /// </remarks>
    public static Task<int> DeleteSnapshotsAsync(
        this DbSet<SavegameSnapshot> dbSet,
        RepoId repoId, SavegameId savegameId,
        IReadOnlyCollection<SavegameSnapshotNumber> numbers,
        CancellationToken cancellationToken)
    {
        if (numbers.Count == 0)
        {
            return Task.FromResult(0);
        }

        return dbSet
            .Where(x => x.RepoId == repoId && x.SavegameId == savegameId && numbers.Contains(x.Number))
            .ExecuteDeleteAsync(cancellationToken);
    }
}


/// <summary>
/// One savegame as a list renders it, and nothing that hangs off it. Its head snapshot and its open
/// claim are read separately - see <see cref="SavegameExtensions.GetRowsAsync"/>.
/// </summary>
public record SavegameRow(
    SavegameId Id,
    SavegameName Name,
    ProfileId? ProfileId,
    DateTimeOffset Created,
    SavegameSnapshotNumber HeadSnapshot,
    DateTimeOffset? ArchivedAt,
    int Version);


/// <summary>
/// One snapshot as a history renders it. Everything the row itself holds, and none of the bytes it
/// addresses - <see cref="SavegameSnapshotRow.ContentHash"/> is what a client turns into a download
/// link when somebody actually wants them.
/// </summary>
public record SavegameSnapshotRow(
    SavegameId SavegameId,
    SavegameSnapshotNumber Number,
    ProfileId? ProfileId,
    RevisionNumber? ProfileRevision,
    string ContentHash,
    long SizeBytes,
    DateTimeOffset Created,
    UserId CreatedBy,
    string? Label,
    SavegameSnapshotOrigin Origin,
    SavegameSnapshotNumber? BaseSnapshot,
    SavegameCheckoutId? CheckoutId)
{
    /// <summary>
    /// What the adapter said about this snapshot, in its own order. Projected rather than left to
    /// the owned collection's own loading, because nothing here materializes a snapshot.
    /// </summary>
    public IReadOnlyList<SavegameDetail> Details { get; init; } = [];

    /// <summary>When retention will delete this snapshot, or <c>null</c> where it is not scheduled.</summary>
    public DateOnly? DeletionScheduledFor { get; init; }

    /// <inheritdoc cref="SavegameSnapshot.DeletionReason"/>
    public DeletionReason? DeletionReason { get; init; }
}


/// <summary>What a savegame's snapshots come to: how many, and how many bytes storage holds for them.</summary>
public readonly record struct SavegameSnapshotTotals(int Count, long Bytes)
{
    public static SavegameSnapshotTotals None => default;
}


/// <summary>One open claim, and the revisions of its savegame's profile it keeps from being deleted.</summary>
public record CheckoutRevisionHold(
    ProfileId ProfileId,
    SavegameId SavegameId,
    UserId HeldBy,
    DateTimeOffset TakenAt,
    RevisionNumber HoldsFromRevision)
{
    public bool Holds(RevisionNumber revision) => revision.Value >= HoldsFromRevision.Value;
}
