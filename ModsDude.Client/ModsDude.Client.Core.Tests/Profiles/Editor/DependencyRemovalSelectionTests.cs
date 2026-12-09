using ModsDude.Client.Core.Profiles.Editor;
using static ModsDude.Client.Core.Tests.Keys;
using static ModsDude.Client.Core.Tests.Profiles.Editor.DependencyRemovalPlannerTests;
using static ModsDude.Client.Core.Tests.Profiles.Editor.EditorFixtures;

namespace ModsDude.Client.Core.Tests.Profiles.Editor;

public class DependencyRemovalSelectionTests
{
    /// <summary>r needs a and c; a needs b; l is locked in the saved profile.</summary>
    private static DependencyRemovalSelection Selection()
    {
        var catalog = Versions(("r", ["a", "c", "l"]), ("a", ["b"]), ("b", []), ("c", ["b"]), ("l", []));
        var draft = Draft(Pin("r", "1"), Pin("l", "1", locked: true)).Pin([Pin("a", "1"), Pin("b", "1"), Pin("c", "1")]).Remove([Mod("r")]);

        return new DependencyRemovalSelection(Plan(draft, catalog, Pin("r", "1")));
    }

    private static DependencyRemovalNode Node(DependencyRemovalSelection selection, string modId)
    {
        static IEnumerable<DependencyRemovalNode> All(DependencyRemovalNode node) => node.Children.SelectMany(All).Prepend(node);

        return selection.Plan.Roots.SelectMany(x => x.Children).SelectMany(All).Single(x => x.ModId == Mod(modId));
    }


    [Fact]
    public void Everything_offered_goes_until_the_user_keeps_something()
    {
        var selection = Selection();

        Assert.Equal([Mod("a"), Mod("b"), Mod("c")], selection.ToRemove);
        Assert.Equal(DependencyRemovalCheck.Removed, selection.StateOf(Node(selection, "a")));
        Assert.Equal(DependencyRemovalCheck.Locked, selection.StateOf(Node(selection, "l")));
    }

    [Fact]
    public void Keeping_a_mod_keeps_what_it_needs_wherever_that_is_listed()
    {
        var selection = Selection();

        selection = selection.Toggle(Node(selection, "c"));

        Assert.Equal(DependencyRemovalCheck.Kept, selection.StateOf(Node(selection, "c")));
        Assert.Equal(DependencyRemovalCheck.NeededByKept, selection.StateOf(Node(selection, "b")));
        Assert.Equal(DependencyRemovalCheck.Partly, selection.StateOf(Node(selection, "a")));
        Assert.Equal([Mod("a")], selection.ToRemove);
    }

    [Fact]
    public void A_mod_needed_by_a_kept_mod_cannot_be_chosen()
    {
        var selection = Selection();
        selection = selection.Toggle(Node(selection, "c"));

        Assert.Same(selection, selection.Toggle(Node(selection, "b")));
    }

    [Fact]
    public void Keeping_a_child_shows_its_parent_in_between()
    {
        var selection = Selection();

        selection = selection.Toggle(Node(selection, "b"));

        Assert.Equal(DependencyRemovalCheck.Kept, selection.StateOf(Node(selection, "b")));
        Assert.Equal(DependencyRemovalCheck.Partly, selection.StateOf(Node(selection, "a")));
        Assert.Equal([Mod("a"), Mod("c")], selection.ToRemove);
    }

    [Fact]
    public void Clicking_a_parent_in_between_lets_everything_under_it_go_again()
    {
        var selection = Selection();
        selection = selection.Toggle(Node(selection, "b"));

        selection = selection.Toggle(Node(selection, "a"));

        Assert.Equal(DependencyRemovalCheck.Removed, selection.StateOf(Node(selection, "a")));
        Assert.Equal([Mod("a"), Mod("b"), Mod("c")], selection.ToRemove);
    }

    [Fact]
    public void Letting_a_kept_mod_go_again_releases_what_it_needs()
    {
        var selection = Selection();
        selection = selection.Toggle(Node(selection, "c"));

        selection = selection.Toggle(Node(selection, "c"));

        Assert.Equal([Mod("a"), Mod("b"), Mod("c")], selection.ToRemove);
    }

    [Fact]
    public void A_locked_mod_cannot_be_chosen_and_never_shows_its_parent_in_between()
    {
        var catalog = Versions(("r", ["a"]), ("a", ["l"]), ("l", []));
        var draft = Draft(Pin("r", "1"), Pin("l", "1", locked: true)).Pin([Pin("a", "1")]).Remove([Mod("r")]);
        var selection = new DependencyRemovalSelection(Plan(draft, catalog, Pin("r", "1")));

        Assert.Same(selection, selection.Toggle(Node(selection, "l")));
        Assert.Equal(DependencyRemovalCheck.Removed, selection.StateOf(Node(selection, "a")));
        Assert.Equal([Mod("a")], selection.ToRemove);
    }
}
