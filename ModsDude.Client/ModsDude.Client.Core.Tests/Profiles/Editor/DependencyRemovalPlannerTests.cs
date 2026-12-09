using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Profiles.Editor;
using static ModsDude.Client.Core.Tests.Keys;
using static ModsDude.Client.Core.Tests.Profiles.Editor.EditorFixtures;

namespace ModsDude.Client.Core.Tests.Profiles.Editor;

public class DependencyRemovalPlannerTests
{
    [Fact]
    public void Dependencies_nothing_else_needs_are_offered_nested_under_what_needs_them()
    {
        var catalog = Versions(("r", ["a"]), ("a", ["b"]), ("b", []));
        var draft = Added(Pin("r", "1"), Pin("a", "1"), Pin("b", "1")).Remove([Mod("r")]);

        var plan = Plan(draft, catalog, Pin("r", "1"));

        Assert.Equal(2, plan.RemovableCount);
        Assert.Equal("r(a(b))", Describe(plan));
    }

    [Fact]
    public void A_dependency_a_staying_pin_needs_is_not_offered()
    {
        var catalog = Versions(("r", ["a"]), ("s", ["a"]), ("a", []));
        var draft = Added(Pin("r", "1"), Pin("s", "1"), Pin("a", "1")).Remove([Mod("r")]);

        Assert.True(Plan(draft, catalog, Pin("r", "1")).IsEmpty);
    }

    [Fact]
    public void A_deeper_dependency_a_staying_pin_needs_stays_while_the_one_above_it_goes()
    {
        var catalog = Versions(("r", ["a"]), ("a", ["b"]), ("s", ["b"]), ("b", []));
        var draft = Added(Pin("r", "1"), Pin("a", "1"), Pin("s", "1"), Pin("b", "1")).Remove([Mod("r")]);

        var plan = Plan(draft, catalog, Pin("r", "1"));

        Assert.Equal("r(a)", Describe(plan));
    }

    [Fact]
    public void A_mod_locked_in_the_saved_profile_is_listed_locked_and_keeps_what_it_needs()
    {
        var catalog = Versions(("r", ["l", "a"]), ("l", ["b"]), ("a", []), ("b", []));
        var draft = Draft(Pin("r", "1"), Pin("l", "1", locked: true), Pin("a", "1"), Pin("b", "1")).Remove([Mod("r")]);

        var plan = Plan(draft, catalog, Pin("r", "1"));

        Assert.Equal("r(a,l!)", Describe(plan));
        Assert.Equal(1, plan.RemovableCount);
    }

    [Fact]
    public void An_adapter_lock_in_the_saved_profile_counts_too()
    {
        var catalog = Versions(("r", ["l"]), ("l", []));
        catalog[Mod("l")] = catalog[Mod("l")] with { Locked = true };
        var draft = Draft(Pin("r", "1"), Pin("l", "1")).Remove([Mod("r")]);

        var plan = Plan(draft, catalog, Pin("r", "1"));

        Assert.True(plan.IsEmpty);
        Assert.Equal("r(l!)", Describe(plan));
    }

    [Fact]
    public void A_lock_on_a_mod_only_this_draft_added_counts_for_nothing()
    {
        var catalog = Versions(("r", ["l"]), ("l", []));
        catalog[Mod("l")] = catalog[Mod("l")] with { Locked = true };
        var draft = Added(Pin("r", "1"), Pin("l", "1", locked: true)).Remove([Mod("r")]);

        Assert.Equal("r(l)", Describe(Plan(draft, catalog, Pin("r", "1"))));
    }

    [Fact]
    public void A_cycle_is_offered_once()
    {
        var catalog = Versions(("r", ["a"]), ("a", ["b"]), ("b", ["a"]));
        var draft = Added(Pin("r", "1"), Pin("a", "1"), Pin("b", "1")).Remove([Mod("r")]);

        Assert.Equal("r(a(b))", Describe(Plan(draft, catalog, Pin("r", "1"))));
    }

    [Fact]
    public void Several_removed_mods_share_one_plan_and_each_mod_appears_once()
    {
        var catalog = Versions(("r1", ["a"]), ("r2", ["a", "b"]), ("a", []), ("b", []));
        var draft = Added(Pin("r1", "1"), Pin("r2", "1"), Pin("a", "1"), Pin("b", "1")).Remove([Mod("r1"), Mod("r2")]);

        var plan = Plan(draft, catalog, Pin("r2", "1"), Pin("r1", "1"));

        Assert.Equal("r1(a) r2(b)", Describe(plan));
        Assert.Equal(2, plan.RemovableCount);
    }

    [Fact]
    public void A_removed_mod_pinned_again_offers_nothing()
    {
        var catalog = Versions(("r", ["a"]), ("a", []));
        var draft = Added(Pin("r", "1"), Pin("a", "1"));

        Assert.True(Plan(draft, catalog, Pin("r", "1")).IsEmpty);
    }

    [Fact]
    public void A_dependency_the_draft_does_not_pin_is_not_offered()
    {
        var catalog = Versions(("r", ["a", "missing"]), ("a", []));
        var draft = Added(Pin("r", "1"), Pin("a", "1")).Remove([Mod("r")]);

        Assert.Equal("r(a)", Describe(Plan(draft, catalog, Pin("r", "1"))));
    }

    [Fact]
    public void The_removed_mods_own_version_names_its_dependencies()
    {
        var catalog = Versions(("a", []), ("b", []));
        catalog[Mod("r")] = Registered("r", "2", 0) with { Dependencies = [Mod("b")] };
        var old = Registered("r", "1", 0) with { Dependencies = [Mod("a")] };
        var draft = Added(Pin("a", "1"), Pin("b", "1"));

        var plan = DependencyRemovalPlanner.Plan(draft, [Pin("r", "1")], x => x.VersionId == V("1") && x.ModId == Mod("r") ? old : catalog[x.ModId]);

        Assert.Equal("r(a)", Describe(plan));
    }


    /// <summary>One version per mod, "1", declaring the given dependencies.</summary>
    internal static Dictionary<ModKey, CatalogModVersion> Versions(params (string ModId, string[] Needs)[] mods)
        => mods.ToDictionary(x => Mod(x.ModId), x => Registered(x.ModId, "1", 0) with { Dependencies = [.. x.Needs.Select(Mod)] });

    /// <summary>A draft that added every pin, with nothing saved.</summary>
    internal static ProfileDraft Added(params ProfileModPin[] pins) => Draft().Pin(pins);

    internal static DependencyRemovalPlan Plan(ProfileDraft draft, Dictionary<ModKey, CatalogModVersion> catalog, params ProfileModPin[] removed)
        => DependencyRemovalPlanner.Plan(draft, removed, x => catalog[x.ModId]);

    /// <summary>"root(child(grandchild),locked!)", roots separated by spaces.</summary>
    internal static string Describe(DependencyRemovalPlan plan)
        => string.Join(" ", plan.Roots.Select(x => $"{x.ModId.Value}({string.Join(",", x.Children.Select(Describe))})"));

    private static string Describe(DependencyRemovalNode node)
        => (node.Locked ? $"{node.ModId.Value}!" : node.ModId.Value)
            + (node.Children.Count > 0 ? $"({string.Join(",", node.Children.Select(Describe))})" : "");
}
