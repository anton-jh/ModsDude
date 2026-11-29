namespace ModsDude.Server.Domain.ModHub;

/// <summary>
/// Where the crawler is with one game, persisted so a restart resumes rather than starts over.
/// </summary>
public class ModHubCrawlState
{
    public required string Game { get; init; }

    /// <summary>The next listing page the sweep in progress reads, or null when none is running.</summary>
    public int? SweepNextPage { get; private set; }

    /// <summary>When a sweep last reached the end of the listing. Null until the first one has.</summary>
    public DateTimeOffset? SweepCompletedAt { get; private set; }

    /// <summary>
    /// The first listing page as the last poll (or the start of the first sweep) read it, in order. The
    /// next poll reads down until it finds this again; see <see cref="ModHubListingChanges"/>.
    /// </summary>
    public List<int> HeadModIds { get; private set; } = [];

    public DateTimeOffset? PolledAt { get; private set; }


    /// <summary>The listing page the sweep reads next: where it stopped, or the first page.</summary>
    public int SweepPage => SweepNextPage ?? 0;

    /// <summary>
    /// As of when a client may take the data to be current. Null until the first sweep has finished
    /// <b>and</b> been followed by a poll: the sweep only fetches mods it has never seen, so an update to
    /// one it read early in a long backfill is only picked up by the poll after it.
    /// </summary>
    public DateTimeOffset? CurrentAsOf => SweepCompletedAt is null ? null : PolledAt;


    public bool IsSweepDue(DateTimeOffset now, TimeSpan interval)
    {
        return SweepNextPage is not null
            || SweepCompletedAt is null
            || now - SweepCompletedAt >= interval;
    }

    /// <summary>
    /// Records that the mods of <see cref="SweepPage"/> are stored, so the sweep resumes after it. The
    /// first sweep has no previous poll to take a head from, so its first page becomes the head: that is
    /// what lets the first poll catch what changed during a long backfill.
    /// </summary>
    public void RecordSweptPage(IReadOnlyList<int> modIds)
    {
        if (SweepPage == 0 && HeadModIds.Count == 0)
        {
            HeadModIds = [.. modIds];
        }

        SweepNextPage = SweepPage + 1;
    }

    public void CompleteSweep(DateTimeOffset now)
    {
        SweepNextPage = null;
        SweepCompletedAt = now;
    }

    public void RecordPoll(IReadOnlyList<int> head, DateTimeOffset now)
    {
        HeadModIds = [.. head];
        PolledAt = now;
    }
}
