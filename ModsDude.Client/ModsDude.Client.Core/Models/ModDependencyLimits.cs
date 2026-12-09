namespace ModsDude.Client.Core.Models;

/// <summary>
/// What a mod version may carry in dependencies, the same limits the server holds a version to. Every
/// set an adapter reads goes through <see cref="Fit"/> before anything shows or sends it.
/// </summary>
public static class ModDependencyLimits
{
    public const int MaximumDependencies = 128;


    /// <summary>
    /// Drops the mod itself and repeats, sorts by id and keeps the first <see cref="MaximumDependencies"/>.
    /// </summary>
    public static IReadOnlyList<ModKey> Fit(ModKey modId, IEnumerable<ModKey> dependencies)
    {
        return [.. dependencies
            .Where(x => x != modId)
            .Distinct()
            .OrderBy(x => x.Value, StringComparer.Ordinal)
            .Take(MaximumDependencies)];
    }
}
