using ModsDude.Client.Core.Models;
using System.Collections.Immutable;

namespace ModsDude.Client.Core.Profiles.Editor;

/// <summary>
/// Which of a <see cref="DependencyRemovalPlan"/>'s mods go, from the one thing the user chooses: the
/// mods they keep. Every checkbox state is derived from that.
/// </summary>
/// <remarks>
/// A kept mod keeps everything it needs, at any depth and wherever it is listed. A mod that goes but
/// has something kept under it is shown in between.
/// </remarks>
public sealed record DependencyRemovalSelection
{
    public DependencyRemovalSelection(DependencyRemovalPlan plan)
        : this(plan, [])
    {
    }

    private DependencyRemovalSelection(DependencyRemovalPlan plan, ImmutableHashSet<ModKey> keptByUser)
    {
        Plan = plan;
        KeptByUser = keptByUser;
        NeededByKept = Closure(plan, keptByUser.SelectMany(x => plan.Needs.GetValueOrDefault(x, [])));
    }


    public DependencyRemovalPlan Plan { get; }

    public ImmutableHashSet<ModKey> KeptByUser { get; }

    /// <summary>What a kept mod needs, at any depth.</summary>
    private ImmutableHashSet<ModKey> NeededByKept { get; }

    /// <summary>The mods to take out, by mod id.</summary>
    public IReadOnlyList<ModKey> ToRemove => [.. Plan.Needs.Keys
        .Where(Removes)
        .OrderBy(x => x.Value, StringComparer.Ordinal)];


    public DependencyRemovalCheck StateOf(DependencyRemovalNode node)
    {
        if (node.Locked)
        {
            return DependencyRemovalCheck.Locked;
        }

        if (NeededByKept.Contains(node.ModId))
        {
            return DependencyRemovalCheck.NeededByKept;
        }

        if (KeptByUser.Contains(node.ModId))
        {
            return DependencyRemovalCheck.Kept;
        }

        return Descendants(node).Any(x => x.Locked is false && Removes(x.ModId) is false)
            ? DependencyRemovalCheck.Partly
            : DependencyRemovalCheck.Removed;
    }

    /// <summary>
    /// What clicking the node's checkbox does: keeps a mod that goes, lets a kept mod go again, and
    /// for one shown in between, lets everything under it go again.
    /// </summary>
    public DependencyRemovalSelection Toggle(DependencyRemovalNode node) => StateOf(node) switch
    {
        DependencyRemovalCheck.Removed => new(Plan, KeptByUser.Add(node.ModId)),
        DependencyRemovalCheck.Kept => new(Plan, KeptByUser.Remove(node.ModId)),
        DependencyRemovalCheck.Partly => new(Plan, KeptByUser.Except(Descendants(node).Select(x => x.ModId))),
        _ => this
    };


    private bool Removes(ModKey modId) => KeptByUser.Contains(modId) is false && NeededByKept.Contains(modId) is false;

    private static IEnumerable<DependencyRemovalNode> Descendants(DependencyRemovalNode node)
        => node.Children.SelectMany(x => Descendants(x).Prepend(x));

    private static ImmutableHashSet<ModKey> Closure(DependencyRemovalPlan plan, IEnumerable<ModKey> start)
    {
        var reached = ImmutableHashSet.CreateBuilder<ModKey>();
        var stack = new Stack<ModKey>(start);

        while (stack.TryPop(out var modId))
        {
            if (reached.Add(modId))
            {
                foreach (var next in plan.Needs.GetValueOrDefault(modId, []))
                {
                    stack.Push(next);
                }
            }
        }

        return reached.ToImmutable();
    }
}


public enum DependencyRemovalCheck
{
    /// <summary>Goes, with everything under it.</summary>
    Removed,

    /// <summary>Goes, but something under it stays.</summary>
    Partly,

    /// <summary>The user chose to keep it.</summary>
    Kept,

    /// <summary>Stays because a kept mod needs it. Cannot be chosen.</summary>
    NeededByKept,

    /// <summary>Locked in the saved profile, so it stays. Cannot be chosen.</summary>
    Locked
}
