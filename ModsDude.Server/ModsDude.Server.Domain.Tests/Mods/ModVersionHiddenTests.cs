using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Storage;

namespace ModsDude.Server.Domain.Tests.Mods;

public class ModVersionHiddenTests
{
    private static readonly DateTimeOffset _registered = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _later = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _evenLater = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);


    [Fact]
    public void A_new_version_is_not_hidden()
    {
        Assert.False(Version().Hidden);
    }

    [Fact]
    public void Hiding_sets_the_flag_and_stamps_the_change()
    {
        var version = Version();

        version.SetHidden(true, _later);

        Assert.True(version.Hidden);
        Assert.Equal(_later, version.Updated);
    }

    [Fact]
    public void Hiding_again_changes_nothing()
    {
        var version = Version();
        version.SetHidden(true, _later);

        version.SetHidden(true, _evenLater);

        Assert.True(version.Hidden);
        Assert.Equal(_later, version.Updated);
    }

    [Fact]
    public void Unhiding_clears_the_flag_and_stamps_the_change()
    {
        var version = Version();
        version.SetHidden(true, _later);

        version.SetHidden(false, _evenLater);

        Assert.False(version.Hidden);
        Assert.Equal(_evenLater, version.Updated);
    }

    [Fact]
    public void Unhiding_a_visible_version_changes_nothing()
    {
        var version = Version();

        version.SetHidden(false, _later);

        Assert.False(version.Hidden);
        Assert.Equal(_registered, version.Updated);
    }


    private static ModVersion Version() => new()
    {
        RepoId = new RepoId(Guid.NewGuid()),
        ModId = new ModId("fs25_testmod"),
        Id = new ModVersionId("1.0.0"),
        SequenceNumber = 0,
        DisplayName = "Test mod",
        Description = "",
        FileName = "FS25_TestMod.zip",
        ContentHash = new string('a', Sha256Hex.Length),
        SizeBytes = 1024,
        Locked = false,
        Created = _registered,
        Updated = _registered
    };
}
