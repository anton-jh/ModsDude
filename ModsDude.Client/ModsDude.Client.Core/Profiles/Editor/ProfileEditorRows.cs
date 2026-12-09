using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Profiles.Editor;

/// <summary>One entry in a row's version selector.</summary>
/// <param name="CouldNotCompare">The ordering could not place this version against the repo's newest.</param>
/// <param name="IsDismissed">The profile has dismissed this version, so it is never offered as an update. Still pickable.</param>
public sealed record ProfileModVersionOption(CatalogModVersion Version, bool CouldNotCompare = false, bool IsDismissed = false)
{
    public string Label
    {
        get
        {
            var label = Version switch
            {
                { IsOnServer: true } => Version.VersionId.Value,
                { Download: RemoteOffer offer } => $"{Version.VersionId.Value} · {offer.SourceName}",
                _ => $"{Version.VersionId.Value}*"
            };

            return IsDismissed ? $"{label} · dismissed" : label;
        }
    }

    public string? Note
    {
        get
        {
            if (Version.IsOnServer)
            {
                return null;
            }

            var action = Version.Download is RemoteOffer offer
                ? $"Downloads from {offer.SourceName} and imports on save."
                : "Imports on save.";

            return CouldNotCompare
                ? $"{action} Importing asks where it goes in the version order."
                : action;
        }
    }
}


public enum AvailableModStatus
{
    InRepo,
    New,

    /// <summary>Not in the repo, and newer than anything the repo holds of the mod.</summary>
    NewVersion
}


/// <summary>A mod the profile neither holds nor held when the editor opened.</summary>
/// <param name="Options">Newest first.</param>
/// <param name="LockedBySource">Whether an enabled profile source that offers this version locks it.</param>
/// <param name="Sources">Where the version comes from, where that needs saying.</param>
public sealed record AvailableModRow(
    ModKey ModId,
    CatalogModVersion Version,
    IReadOnlyList<ProfileModVersionOption> Options,
    AvailableModStatus Status,
    bool OrderNotSettled,
    bool IsIgnored,
    bool LockedBySource,
    string? Sources,
    string? SortCaption,
    string? SortTooltip);


/// <summary>
/// A mod an enabled savegame source lists that no source offers any version of, and that the profile
/// neither holds nor held when the editor opened. It is there to be seen, so the user knows what to
/// look for; it cannot be added.
/// </summary>
/// <param name="Title">The title the first save listing it recorded, or null.</param>
/// <param name="Version">The version the first save listing it recorded, or null.</param>
/// <param name="Sources">The saves listing it, where more than one savegame source is enabled.</param>
public sealed record MissingModRow(ModKey ModId, string? Title, ModVersionKey? Version, string? Sources)
{
    public string Name => Title ?? ModId.Value;
}


/// <summary>A mod in the draft, or in the saved profile and taken out of the draft.</summary>
/// <param name="Pin">What the draft pins, with the version's own adapter lock. Null when taken out.</param>
/// <param name="Saved">What the saved profile pins, or null.</param>
/// <param name="Options">Newest first.</param>
/// <param name="HasUnsettledVersion">
/// The pin is unlocked and a visible version exists that the ordering could not place against the repo's newest.
/// </param>
/// <param name="NotInSources">No enabled source offers any version of the mod.</param>
/// <param name="Added">When the mod entered the profile at this version. Null for what only the draft has done.</param>
/// <param name="MissingDependencies">What the pinned version declares it needs that the draft does not pin. Empty when taken out.</param>
/// <param name="MissingDependenciesTooltip">Names <paramref name="MissingDependencies"/>, or null where there are none.</param>
/// <param name="RemovableDependencies">
/// How many of what the saved version needs could be taken out with it, by <see cref="DependencyRemovalPlanner"/>. Zero unless taken out.
/// </param>
public sealed record PinnedModRow(
    ModKey ModId,
    CatalogModVersion Version,
    IReadOnlyList<ProfileModVersionOption> Options,
    ProfileModPin? Pin,
    ProfileModPin? Saved,
    ProfileModLock Lock,
    ProfileModTouch Touch,
    string? TouchTooltip,
    ProfileModUpdate? Update,
    bool HasUnsettledVersion,
    bool NotInSources,
    DateTimeOffset? Added,
    IReadOnlyList<ModKey> MissingDependencies,
    string? MissingDependenciesTooltip,
    int RemovableDependencies,
    string? SortCaption,
    string? SortTooltip)
{
    public bool IsTakenOut => Pin is null;

    public bool HasMissingDependencies => MissingDependencies.Count > 0;

    public bool IsPending => Pin is not null && Version.IsOnServer is false;

    /// <summary>Whether the Updates filter shows the row. A locked pin's newer version is not counted as an update.</summary>
    public bool ShowsUnderUpdates => IsTakenOut is false && Lock.IsLocked is false && (Update is not null || HasUnsettledVersion);

    /// <summary>Pins a download whose file turned out to be something else, so a save will ask what to do instead.</summary>
    public bool IsBrokenDownload => Pin is not null && Version.Download is { IsBroken: true };
}
