using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Profiles.Editor;
using static ModsDude.Client.Core.Tests.Keys;
using static ModsDude.Client.Core.Tests.Profiles.Editor.EditorFixtures;

namespace ModsDude.Client.Core.Tests.Profiles.Editor;

/// <summary>What the right list shows about dependencies.</summary>
public class ProfileEditorDependencyTests
{
    private static readonly CatalogModVersion[] _versions =
    [
        Registered("trailer", "1", 0) with { Dependencies = [Mod("base"), Mod("pack")] },
        Registered("base", "1", 0),
        Registered("pack", "1", 0) with { Name = "Pack Deluxe" }
    ];


    [Fact]
    public void A_pin_lists_what_it_needs_that_the_draft_does_not_pin()
    {
        var state = Compute(Inputs(Draft(Pin("trailer", "1"), Pin("base", "1")), _versions));

        Assert.Equal([Mod("pack")], state.Row("trailer").MissingDependencies);
        Assert.Equal($"Missing dependencies{Environment.NewLine}Pack Deluxe", state.Row("trailer").MissingDependenciesTooltip);
        Assert.Empty(state.Row("base").MissingDependencies);
        Assert.Null(state.Row("base").MissingDependenciesTooltip);
        Assert.Equal(1, state.MissingDependenciesCount);
    }

    [Fact]
    public void A_missing_dependency_the_catalog_does_not_know_is_named_by_its_id()
    {
        var state = Compute(Inputs(Draft(Pin("trailer", "1")), _versions[0]));

        Assert.Equal($"Missing dependencies{Environment.NewLine}base{Environment.NewLine}pack", state.Row("trailer").MissingDependenciesTooltip);
    }

    [Fact]
    public void A_taken_out_pin_has_no_missing_dependencies()
    {
        var draft = Draft(Pin("trailer", "1")).Remove([Mod("trailer")]);

        var state = Compute(Inputs(draft, _versions));

        Assert.Empty(state.Row("trailer").MissingDependencies);
        Assert.Equal(0, state.MissingDependenciesCount);
    }

    [Fact]
    public void The_missing_dependencies_filter_shows_only_those_pins()
    {
        var inputs = Inputs(Draft(Pin("trailer", "1"), Pin("base", "1")), _versions) with { PinnedFilter = PinnedModFilter.MissingDependencies };

        Assert.Equal(["trailer"], Compute(inputs).PinnedShown.Shown());
    }

    [Fact]
    public void A_taken_out_pin_counts_what_could_go_with_it()
    {
        var draft = Draft(Pin("trailer", "1"), Pin("base", "1"), Pin("pack", "1")).Remove([Mod("trailer")]);

        var state = Compute(Inputs(draft, _versions));

        Assert.Equal(2, state.Row("trailer").RemovableDependencies);
        Assert.Equal(0, state.Row("base").RemovableDependencies);
    }

    [Fact]
    public void A_pin_that_stays_counts_nothing_to_remove()
    {
        var state = Compute(Inputs(Draft(Pin("trailer", "1"), Pin("base", "1"), Pin("pack", "1")), _versions));

        Assert.Equal(0, state.Row("trailer").RemovableDependencies);
    }
}
