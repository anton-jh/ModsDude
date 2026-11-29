using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Savegames;

/// <summary>
/// The part of a savegame's history read so far: two logs, snapshots and claims, each paged newest
/// first on its own, and the stretch of time both are read across.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only what both logs cover is shown.</b> Each log is read down to its own oldest row, and only
/// moments newer than the higher of the two (the <see cref="Frontier"/>) are known to be complete.
/// Rows at or below it wait until the other log catches up, so reading further only ever adds rows
/// older than every row already shown.
/// </para>
/// <para>
/// A claim's ending can't be cut off by the frontier. Claims don't overlap in time, so a claim that
/// ends above the frontier is the newest one taken below it at most, which the claims log has read.
/// </para>
/// </remarks>
/// <param name="HeadSnapshot">The snapshot that was current when the first page was read.</param>
public sealed record SavegameTimeline(
    IReadOnlyList<SavegameSnapshotDto> Snapshots,
    string? SnapshotsCursor,
    int HeadSnapshot,
    IReadOnlyList<SavegameCheckoutDto> Claims,
    string? ClaimsCursor)
{
    public static SavegameTimeline From(GetSavegameSnapshotsResponse snapshots, GetSavegameCheckoutsResponse claims)
        => new([.. snapshots.Snapshots], snapshots.NextCursor, snapshots.HeadSnapshot, [.. claims.Checkouts], claims.NextCursor);

    public bool HasOlder => SnapshotsCursor is not null || ClaimsCursor is not null;

    /// <summary>
    /// The moment everything newer than which has been read from both logs, or <c>null</c> once both
    /// are read to the end.
    /// </summary>
    public DateTimeOffset? Frontier
    {
        get
        {
            var snapshots = SnapshotsCursor is null ? (DateTimeOffset?)null : OldestSnapshot;
            var claims = ClaimsCursor is null ? (DateTimeOffset?)null : OldestClaim;

            return (snapshots, claims) switch
            {
                (null, null) => null,
                (DateTimeOffset s, null) => s,
                (null, DateTimeOffset c) => c,
                (DateTimeOffset s, DateTimeOffset c) => s > c ? s : c
            };
        }
    }

    /// <summary>Whether the snapshots log holds the frontier up, and so is the one to read further.</summary>
    public bool NeedsOlderSnapshots => SnapshotsCursor is not null && OldestSnapshot >= Frontier;

    /// <summary>Whether the claims log holds the frontier up, and so is the one to read further.</summary>
    public bool NeedsOlderClaims => ClaimsCursor is not null && OldestClaim >= Frontier;

    public IReadOnlyList<SavegameSnapshotDto> ShownSnapshots => [.. Snapshots.Where(x => IsShown(x.Created))];

    public IReadOnlyList<SavegameCheckoutDto> ShownClaims => [.. Claims.Where(x => IsShown(x.TakenAt))];

    /// <summary>The shown claims whose ending is a row of its own. See <see cref="SavegameTimelineRules.EndingsToShow"/>.</summary>
    public IReadOnlyList<SavegameCheckoutDto> ShownEndings => SavegameTimelineRules.EndingsToShow(ShownSnapshots, ShownClaims);

    /// <summary>Adds the next older page of either log, or both, below what is already read.</summary>
    public SavegameTimeline Append(GetSavegameSnapshotsResponse? olderSnapshots, GetSavegameCheckoutsResponse? olderClaims)
        => this with
        {
            Snapshots = olderSnapshots is null ? Snapshots : [.. Snapshots, .. olderSnapshots.Snapshots],
            SnapshotsCursor = olderSnapshots is null ? SnapshotsCursor : olderSnapshots.NextCursor,
            Claims = olderClaims is null ? Claims : [.. Claims, .. olderClaims.Checkouts],
            ClaimsCursor = olderClaims is null ? ClaimsCursor : olderClaims.NextCursor
        };

    /// <summary>
    /// Whether this reads at least as far back as a timeline whose frontier was
    /// <paramref name="frontier"/>, so a reload can keep the depth the user had.
    /// </summary>
    public bool Reaches(DateTimeOffset? frontier) => Frontier is not DateTimeOffset mine || (frontier is DateTimeOffset theirs && mine <= theirs);


    // A log with a cursor always holds a full page, so it is never empty; DateTimeOffset.MaxValue would
    // hide everything rather than claim a moment nothing has covered.
    private DateTimeOffset OldestSnapshot => Snapshots.Count == 0 ? DateTimeOffset.MaxValue : Snapshots[^1].Created;

    private DateTimeOffset OldestClaim => Claims.Count == 0 ? DateTimeOffset.MaxValue : Claims[^1].TakenAt;

    private bool IsShown(DateTimeOffset moment) => Frontier is not DateTimeOffset frontier || moment > frontier;
}
