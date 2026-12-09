namespace ModsDude.Client.Core.Models;

/// <summary>
/// One mod archive found on disk - already one record per version, since one file is one version.
/// </summary>
/// <param name="Id">
/// Normalized by the adapter that produced it. The type is what stops an un-normalized id reaching
/// the server; see <see cref="ModKey"/>.
/// </param>
/// <param name="GetStream">Opens the mod file itself, for upload.</param>
public record LocalMod(ModKey Id, ModVersionKey Version, string Name, string Description, Func<Stream> GetStream)
{
    /// <summary>The archive this was read from. Names which file a source contributed.</summary>
    public required string FilePath { get; init; }

    /// <summary>
    /// What the archive is called, in the casing the disk spells it. Registered alongside
    /// <see cref="Id"/> so that a mod folder somewhere else gets this name rather than the
    /// normalized id; see <see cref="ModFileName"/>.
    /// </summary>
    public ModFileName FileName => ModFileName.ForFile(Id, FilePath);

    /// <summary>
    /// The archive's size. The only content signal a scan can afford - hashing every archive in a
    /// mod folder would read tens of gigabytes - so it is what tells two sources claiming the same
    /// mod and version apart.
    /// </summary>
    public required long FileLength { get; init; }

    /// <summary>
    /// Small square image used in list rows. Null when the mod doesn't ship one.
    /// </summary>
    public ModImage? Icon { get; init; }

    /// <summary>
    /// Larger presentation images for the details view. Frequently empty - script-only mods
    /// usually ship nothing but an icon.
    /// </summary>
    public IReadOnlyList<ModImage> Images { get; init; } = [];

    public string? Author { get; init; }

    /// <summary>
    /// Whether the mod is version-sensitive, as the archive itself declares it. Re-derived from
    /// every file rather than carried forward from the last one: what makes a mod version-sensitive
    /// is declared in every version of it, so derivation comes out consistent without anything
    /// having to remember an answer - and without a prompt at import.
    /// </summary>
    public bool Locked { get; init; }

    /// <summary>
    /// What the adapter tagged this archive with, for searching by. Only keys the adapter declared -
    /// see <see cref="GameAdapters.IBaseModAdapter.Attributes"/>. Fitted to <see cref="ModAttributeLimits"/>.
    /// </summary>
    public IReadOnlyList<ModAttribute> Attributes
    {
        get => _attributes;
        init => _attributes = ModAttributeLimits.Fit(value);
    }

    /// <summary>
    /// The other mods this archive declares it needs. Fitted to <see cref="ModDependencyLimits"/>.
    /// </summary>
    public IReadOnlyList<ModKey> Dependencies
    {
        get => _dependencies;
        init => _dependencies = ModDependencyLimits.Fit(Id, value);
    }

    private readonly IReadOnlyList<ModAttribute> _attributes = [];
    private readonly IReadOnlyList<ModKey> _dependencies = [];
}
