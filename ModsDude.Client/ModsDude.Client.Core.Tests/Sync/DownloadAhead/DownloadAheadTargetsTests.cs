using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Sync.DownloadAhead;

namespace ModsDude.Client.Core.Tests.Sync.DownloadAhead;

public class DownloadAheadTargetsTests
{
    private static readonly Guid _repoId = Guid.Parse("10000000-0000-0000-0000-000000000000");
    private static readonly Guid _profileId = Guid.Parse("20000000-0000-0000-0000-000000000000");
    private static readonly ActiveProfile _active = new(_repoId, _profileId);
    private static readonly ModTargetRef _client = Keys.Target("mods");
    private static readonly ModTargetRef _server = Keys.Target("server");


    [Fact]
    public void A_folder_applied_from_an_older_revision_of_the_followed_profile_is_a_target()
    {
        var target = Assert.Single(Compute(head: 5, Applied(_client, revision: 4)));

        Assert.Equal(new DownloadAheadKey(_repoId, _profileId, 5), target.Key);
        Assert.Equal(["C:\\games\\mods"], target.Folders.Select(x => x.Path));
    }

    [Fact]
    public void A_folder_already_on_head_is_not()
    {
        Assert.Empty(Compute(head: 5, Applied(_client, revision: 5)));
    }

    [Fact]
    public void Only_the_folders_behind_head_are_listed()
    {
        var target = Assert.Single(Compute(head: 5, Applied(_client, revision: 4), Applied(_server, revision: 5)));

        Assert.Equal(["C:\\games\\mods"], target.Folders.Select(x => x.Path));
    }

    [Fact]
    public void A_pinned_game_is_not_a_target()
    {
        Assert.Empty(Compute(head: 5, required: 3, Applied(_client, revision: 3)));
    }

    [Fact]
    public void A_head_not_known_yet_is_not_a_target()
    {
        Assert.Empty(Compute(head: null, Applied(_client, revision: 4)));
    }

    [Fact]
    public void A_gone_repo_is_not_a_target()
    {
        Assert.Empty(Compute(head: 5, repoGone: true, Applied(_client, revision: 4)));
    }

    [Fact]
    public void A_folder_never_applied_or_applied_from_another_profile_is_not_a_target()
    {
        var other = Applied(_client, revision: 4) with { ProfileId = Guid.NewGuid() };

        Assert.Empty(Compute(head: 5, other));
        Assert.Empty(Compute(head: 5));
    }

    [Fact]
    public void A_game_following_no_profile_is_not_a_target()
    {
        var candidate = new DriftCandidate(Keys.Game(), "Farming Simulator 25", [new GameModFolder(_client, "C:\\games\\mods")], null);

        Assert.Empty(DownloadAheadTargets.Compute([candidate], (_, _) => null, _ => 5, _ => false, _ => Applied(_client, revision: 4)));
    }

    [Fact]
    public void Targets_come_out_in_the_same_order_whatever_order_the_games_are_in()
    {
        var first = Candidate(Keys.Game("fs22"), Keys.Target(discriminator: "fs22"));
        var second = Candidate(Keys.Game("fs25"), Keys.Target(discriminator: "fs25"));

        SyncManifest Manifest(ModTargetRef target) => Applied(target, revision: 4);

        var once = DownloadAheadTargets.Compute([first, second], (_, _) => null, _ => 5, _ => false, Manifest);
        var again = DownloadAheadTargets.Compute([second, first], (_, _) => null, _ => 5, _ => false, Manifest);

        Assert.Equal(once.Select(x => x.Game), again.Select(x => x.Game));
    }


    private static IReadOnlyList<DownloadAheadTarget> Compute(int? head, params SyncManifest[] manifests)
        => Compute(head, required: null, repoGone: false, manifests);

    private static IReadOnlyList<DownloadAheadTarget> Compute(int? head, int? required, params SyncManifest[] manifests)
        => Compute(head, required, repoGone: false, manifests);

    private static IReadOnlyList<DownloadAheadTarget> Compute(int? head, bool repoGone, params SyncManifest[] manifests)
        => Compute(head, required: null, repoGone, manifests);

    private static IReadOnlyList<DownloadAheadTarget> Compute(int? head, int? required, bool repoGone, SyncManifest[] manifests)
    {
        var candidate = new DriftCandidate(
            Keys.Game(),
            "Farming Simulator 25",
            [new GameModFolder(_client, "C:\\games\\mods"), new GameModFolder(_server, "D:\\server\\mods")],
            _active);

        return DownloadAheadTargets.Compute(
            [candidate],
            (_, _) => required,
            _ => head,
            _ => repoGone,
            target => manifests.FirstOrDefault(x => x.Target == target));
    }

    private static DriftCandidate Candidate(GameIdentity game, ModTargetRef target)
        => new(game, game.ToString(), [new GameModFolder(target, $"C:\\{game}\\mods")], _active);

    private static SyncManifest Applied(ModTargetRef target, int revision) => new()
    {
        Target = target,
        RepoId = _repoId,
        ProfileId = _profileId,
        ProfileRevision = revision,
        SyncedAt = DateTimeOffset.UnixEpoch,
        ModFolder = "C:\\games\\mods",
        Entries = []
    };
}
