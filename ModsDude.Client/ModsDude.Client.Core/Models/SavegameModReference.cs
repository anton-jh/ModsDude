namespace ModsDude.Client.Core.Models;

/// <summary>
/// A mod a savegame lists as played with, the version it recorded and the title it showed, where it
/// recorded them.
/// </summary>
public sealed record SavegameModReference(ModKey ModId, ModVersionKey? Version, string? Title);
