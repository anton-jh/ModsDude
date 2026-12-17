using ModsDude.Client.Core.Profiles;
using static ModsDude.Client.Core.Tests.Keys;
using static ModsDude.Client.Core.Tests.Profiles.Editor.EditorFixtures;

namespace ModsDude.Client.Core.Tests.Profiles.Editor;

/// <summary>Versions the repo has hidden: never offered, but kept where a profile pins them.</summary>
public class ProfileEditorHiddenTests
{
    [Fact]
    public void A_mod_with_only_hidden_versions_is_left_out_of_the_left_list()
    {
        var state = Compute(Inputs(Draft(), Registered("hidden", "1.0", 0).Hidden(), Registered("shown", "1.0", 0)));

        Assert.Equal(["shown"], state.Available.Shown());
    }

    [Fact]
    public void A_left_rows_selector_leaves_out_hidden_versions()
    {
        var state = Compute(Inputs(Draft(), Registered("m", "1.0", 0), Registered("m", "2.0", 1).Hidden()));

        var row = Assert.Single(state.Available);
        Assert.Equal(V("1.0"), row.Version.VersionId);
        Assert.Equal([V("1.0")], row.Options.Select(x => x.Version.VersionId));
    }

    [Fact]
    public void A_local_file_of_a_hidden_version_is_not_offered()
    {
        var hidden = Registered("m", "1.0", 0).Hidden() with { IsLocal = true, FoundIn = Local("m", "1.0").FoundIn };

        var state = Compute(Inputs(Draft(), hidden));

        Assert.Empty(state.Available);
    }

    [Fact]
    public void A_pinned_hidden_version_stays_pinned_and_in_its_selector()
    {
        var state = Compute(Inputs(Draft(Pin("m", "1.0")), Registered("m", "1.0", 0).Hidden(), Registered("m", "2.0", 1)));

        var row = state.Row("m");
        Assert.Equal(V("1.0"), row.Version.VersionId);
        Assert.Equal([V("2.0"), V("1.0")], row.Options.Select(x => x.Version.VersionId));
        Assert.Empty(state.Available);
    }

    [Fact]
    public void A_hidden_version_added_to_the_draft_is_shown_as_pinned()
    {
        var draft = Draft().ReplacePins([Pin("m", "1.0")]);

        var state = Compute(Inputs(draft, Registered("m", "1.0", 0).Hidden(), Registered("m", "2.0", 1)));

        var row = state.Row("m");
        Assert.Equal(V("1.0"), row.Version.VersionId);
        Assert.Equal(ProfileModTouch.Added, row.Touch);
        Assert.Empty(state.Available);
    }

    [Fact]
    public void A_newer_hidden_version_is_not_an_update()
    {
        var state = Compute(Inputs(Draft(Pin("m", "1.0")), Registered("m", "1.0", 0), Registered("m", "2.0", 1).Hidden()));

        Assert.False(state.Updates.HasAny);
        Assert.Equal([V("1.0")], state.Row("m").Options.Select(x => x.Version.VersionId));
    }

    [Fact]
    public void A_visible_version_newer_than_a_hidden_one_is_still_an_update()
    {
        var state = Compute(Inputs(Draft(Pin("m", "1.0")), Registered("m", "1.0", 0), Registered("m", "2.0", 1).Hidden(), Registered("m", "3.0", 2)));

        var update = Assert.Single(state.Updates.Available);
        Assert.Equal(V("3.0"), update.To);
    }
}
