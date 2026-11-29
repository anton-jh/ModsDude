using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Domain.Tests.Savegames;

public class SavegameSnapshotRequestTests
{
    private static readonly DateTimeOffset _at = new(2026, 3, 3, 20, 0, 0, TimeSpan.Zero);


    [Fact]
    public void A_request_answers_its_own_id_and_no_other()
    {
        var first = new SavegameSnapshotRequestId(Guid.NewGuid());
        var request = Create(first);

        Assert.True(request.Answers(first));
        Assert.False(request.Answers(new SavegameSnapshotRequestId(Guid.NewGuid())));
    }

    /// <summary>
    /// A client only repeats its latest request, so a newer one replaces the record and the older
    /// one is no longer answered.
    /// </summary>
    [Fact]
    public void A_newer_request_replaces_the_older_one_and_its_answer()
    {
        var first = new SavegameSnapshotRequestId(Guid.NewGuid());
        var second = new SavegameSnapshotRequestId(Guid.NewGuid());
        var takenFrom = new SavegameCheckoutId(Guid.NewGuid());
        var request = Create(first);

        request.Replace(second, _at.AddHours(1), new SavegameSnapshotNumber(8), callerHoldsClaim: false, takenFrom);

        Assert.False(request.Answers(first));
        Assert.True(request.Answers(second));
        Assert.Equal(_at.AddHours(1), request.At);
        Assert.Equal(new SavegameSnapshotNumber(8), request.AnsweredWith);
        Assert.False(request.CallerHoldsClaim);
        Assert.Equal(takenFrom, request.TakenFrom);
    }


    private static SavegameSnapshotRequest Create(SavegameSnapshotRequestId requestId) => new(
        new RepoId(Guid.NewGuid()),
        new SavegameId(Guid.NewGuid()),
        new UserId("anton"),
        requestId,
        _at,
        new SavegameSnapshotNumber(7),
        callerHoldsClaim: true,
        takenFrom: null);
}
