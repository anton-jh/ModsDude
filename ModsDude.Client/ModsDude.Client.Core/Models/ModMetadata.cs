namespace ModsDude.Client.Core.Models;

/// <summary>
/// What an adapter reads from a mod file beyond its identity, as the metadata backfill sends it.
/// </summary>
/// <param name="Dependencies">
/// The other mods the file declares it needs, normalized and filtered by the adapter. Fitted to
/// <see cref="ModDependencyLimits"/> once the mod's own id is known.
/// </param>
public sealed record ModMetadata(IReadOnlyList<ModAttribute> Attributes, IReadOnlyList<ModKey> Dependencies);
