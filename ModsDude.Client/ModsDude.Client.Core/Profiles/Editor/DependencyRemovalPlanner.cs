using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Profiles.Editor;

/// <summary>
/// Which dependencies of mods just taken out of a draft could go with them: pins reachable from the
/// removed mods through what they declare, at any depth, that no pin staying in the draft needs.
/// </summary>
/// <remarks>
/// A mod in the saved profile that is locked stays, so what it needs stays too. It is listed, so the
/// user can see why, but cannot be chosen. A lock on a mod only this draft added counts for nothing.
/// </remarks>
public static class DependencyRemovalPlanner
{
    private static readonly IComparer<ModKey> _byModId = Comparer<ModKey>.Create((left, right) => string.CompareOrdinal(left.Value, right.Value));


    /// <param name="removed">The pins taken out. Any the draft pins again are left out.</param>
    /// <param name="resolve">The catalog's version for a pin, which names its dependencies and adapter lock.</param>
    public static DependencyRemovalPlan Plan(
        ProfileDraft draft,
        IEnumerable<ProfileModPin> removed,
        Func<ProfileModPin, CatalogModVersion> resolve)
    {
        var roots = removed
            .Where(x => draft.Pins.ContainsKey(x.ModId) is false)
            .DistinctBy(x => x.ModId)
            .Order(Comparer<ProfileModPin>.Create((left, right) => _byModId.Compare(left.ModId, right.ModId)))
            .ToList();

        var needs = new Dictionary<ModKey, IReadOnlyList<ModKey>>();

        IReadOnlyList<ModKey> NeedsOf(ModKey modId)
        {
            if (needs.TryGetValue(modId, out var known) is false)
            {
                needs[modId] = known = draft.Pins.TryGetValue(modId, out var pin)
                    ? [.. resolve(pin).Dependencies.Where(draft.Pins.ContainsKey)]
                    : [];
            }

            return known;
        }

        var rootNeeds = roots.ToDictionary(x => x.ModId, x => (IReadOnlyList<ModKey>)[.. resolve(x).Dependencies.Where(draft.Pins.ContainsKey)]);
        var reached = Reach(rootNeeds.Values.SelectMany(x => x), NeedsOf);

        var locked = reached.Where(x => IsLockedInSaved(draft, x, resolve)).ToHashSet();

        // The largest set no staying pin needs: drop whatever a pin outside the set needs, until
        // nothing more drops. Locked mods start outside, so what they need is dropped with them.
        var removable = reached.Except(locked).ToHashSet();
        bool dropped;

        do
        {
            var needed = draft.Pins.Keys.Where(x => removable.Contains(x) is false).SelectMany(NeedsOf).ToHashSet();
            dropped = removable.RemoveWhere(needed.Contains) > 0;
        }
        while (dropped);

        // A locked mod is listed only where it would otherwise have gone: nothing staying needs it
        // but the other mods listed.
        var listedLocked = locked
            .Where(x => draft.Pins.Keys
                .Where(pin => removable.Contains(pin) is false && locked.Contains(pin) is false)
                .All(pin => NeedsOf(pin).Contains(x) is false))
            .ToHashSet();

        var listed = removable.Union(listedLocked).ToHashSet();
        var placed = new HashSet<ModKey>();

        // Breadth first, so each mod sits under the nearest mod that needs it.
        var rootNodes = new List<(ProfileModPin Root, List<Builder> Children)>();
        var queue = new Queue<(ModKey ModId, List<Builder> Children)>();

        foreach (var root in roots)
        {
            var children = new List<Builder>();
            rootNodes.Add((root, children));
            queue.Enqueue((root.ModId, children));
        }

        while (queue.TryDequeue(out var current))
        {
            var currentNeeds = rootNeeds.TryGetValue(current.ModId, out var ofRoot) ? ofRoot : NeedsOf(current.ModId);

            foreach (var dependency in currentNeeds.Order(_byModId))
            {
                if (listed.Contains(dependency) && placed.Add(dependency))
                {
                    var node = new Builder(dependency, locked.Contains(dependency));
                    current.Children.Add(node);

                    // A locked mod stays, and so does all it needs: nothing under it is listed.
                    if (node.Locked is false)
                    {
                        queue.Enqueue((dependency, node.Children));
                    }
                }
            }
        }

        return new DependencyRemovalPlan(
            [.. rootNodes.Where(x => x.Children.Count > 0).Select(x => new DependencyRemovalRoot(x.Root.ModId, [.. x.Children.Select(child => child.Build())]))],
            removable.ToDictionary(x => x, x => (IReadOnlyList<ModKey>)[.. NeedsOf(x).Where(removable.Contains)]));
    }


    /// <summary>Every pin reachable from <paramref name="start"/>. The removed mods are not pins, so none is reached.</summary>
    private static HashSet<ModKey> Reach(IEnumerable<ModKey> start, Func<ModKey, IReadOnlyList<ModKey>> needsOf)
    {
        var reached = new HashSet<ModKey>();
        var stack = new Stack<ModKey>(start);

        while (stack.TryPop(out var modId))
        {
            if (reached.Add(modId))
            {
                foreach (var next in needsOf(modId))
                {
                    stack.Push(next);
                }
            }
        }

        return reached;
    }

    private static bool IsLockedInSaved(ProfileDraft draft, ModKey modId, Func<ProfileModPin, CatalogModVersion> resolve)
    {
        var pin = draft.Pins[modId];

        return draft.Saved.ContainsKey(modId) && new ProfileModLock(resolve(pin).Locked, pin.Lock.ByProfile).IsLocked;
    }


    private sealed class Builder(ModKey modId, bool locked)
    {
        public ModKey ModId { get; } = modId;
        public bool Locked { get; } = locked;
        public List<Builder> Children { get; } = [];

        public DependencyRemovalNode Build() => new(ModId, Locked, [.. Children.Select(x => x.Build())]);
    }
}


/// <summary>What could go with the removed mods, nested under the mods that need it.</summary>
/// <param name="Roots">The removed mods that have something to offer, by mod id.</param>
/// <param name="Needs">Each removable mod's dependencies among the removable mods.</param>
public sealed record DependencyRemovalPlan(
    IReadOnlyList<DependencyRemovalRoot> Roots,
    IReadOnlyDictionary<ModKey, IReadOnlyList<ModKey>> Needs)
{
    /// <summary>How many mods can be chosen for removal.</summary>
    public int RemovableCount => Needs.Count;

    public bool IsEmpty => Needs.Count == 0;
}

/// <summary>A removed mod, not itself offered, with what could go with it.</summary>
public sealed record DependencyRemovalRoot(ModKey ModId, IReadOnlyList<DependencyRemovalNode> Children);

/// <param name="Locked">Locked in the saved profile, so it stays and cannot be chosen.</param>
public sealed record DependencyRemovalNode(ModKey ModId, bool Locked, IReadOnlyList<DependencyRemovalNode> Children);
