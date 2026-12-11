using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Wpf.Mods;

/// <summary>
/// What a row says about a mod version, for one page's purposes.
/// </summary>
/// <remarks>
/// Judgment, not fact. The facts - <see cref="CatalogModVersion.IsLocal"/> and
/// <see cref="CatalogModVersion.IsOnServer"/> - live on the version and are never stored as a
/// three-state, because storing the derived value means two sources of truth for one question.
/// "New" means different things on the import list and in the profile editor, which is why the
/// derivation belongs to the page that has a context rather than to the model.
/// </remarks>
public enum ModDisplayStatus
{
    None,

    /// <summary>Not in the repo. Saving imports it.</summary>
    New,

    /// <summary>Newer than anything the repo holds, of a mod the profile does not pin.</summary>
    NewVersion,

    AlreadyInRepo,

    /// <summary>A version the draft pins and the repo does not hold: a save uploads it first.</summary>
    ImportsOnSave,

    /// <summary>A version the draft pins that a remote source offers: a save downloads and uploads it first.</summary>
    DownloadsOnSave,

    /// <summary>A version a member hid for everyone in the repo.</summary>
    Hidden
}

public static class ModDisplayStatusExtensions
{
    /// <summary>
    /// How the import and management lists read a version: registered or not. No version-string
    /// parsing is involved - a local version either has a server counterpart or it does not.
    /// </summary>
    public static ModDisplayStatus GetImportStatus(this CatalogModVersion version)
    {
        return version.IsOnServer ? ModDisplayStatus.AlreadyInRepo : ModDisplayStatus.New;
    }
}
