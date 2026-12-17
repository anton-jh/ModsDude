using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Retention;
using ModsDude.Server.Domain.Storage;

namespace ModsDude.Server.Domain.Mods;

public class ModVersion
{
    public const int MaximumAttributes = 32;
    public const int MaximumDependencies = 128;

    /// <summary>
    /// Counted in references, so an image stored in two renditions counts twice. Far beyond any real
    /// gallery: the largest one measured comes to 470.
    /// </summary>
    public const int MaximumImages = 1000;

    private readonly List<ModAttribute> _attributes = [];
    private readonly List<ModDependency> _dependencies = [];
    private readonly List<ModImageReference> _images = [];


    public required RepoId RepoId { get; init; }
    public required ModId ModId { get; init; }
    public required ModVersionId Id { get; init; }

    public required int SequenceNumber { get; set; }
    public required string DisplayName { get; set; }
    public required string Description { get; set; }

    /// <summary>
    /// What the file is called on disk, in the casing it was imported with. Validated against
    /// <see cref="ModFileName"/> at registration, which is also what makes it safe to interpolate
    /// into a path on somebody else's machine.
    /// </summary>
    /// <remarks>
    /// Per version rather than per mod because there is no per-mod row to put it on, and because a
    /// mod can genuinely change what it calls itself between versions. A client installs one file
    /// per mod, so the version it installs is the one that decides the name in the folder.
    /// </remarks>
    public required string FileName { get; set; }

    /// <summary>
    /// SHA-256 of the mod file. A real property rather than a <see cref="ModAttribute"/>: the
    /// system depends on it to address content, so it cannot be something an adapter may omit.
    /// </summary>
    public required string ContentHash { get; set; }

    /// <summary>
    /// How big the stored file is, in bytes. Read from storage at registration rather than taken from the
    /// client - the API never sees the bytes, so what an uploader says about them is only ever a claim -
    /// and what lets a client say what an apply will download before it starts one.
    /// </summary>
    public required long SizeBytes { get; set; }

    /// <summary>
    /// The mod itself is version-sensitive, as determined by the adapter from the mod file at
    /// registration. The per-profile override is <see cref="Profiles.ProfileModPin.Locked"/>.
    /// </summary>
    public required bool Locked { get; set; }

    /// <summary>
    /// Left out of the repo's mod list and of every profile editor's offers, for everyone in the repo.
    /// A profile that pins it keeps it. Set through <see cref="SetHidden"/>.
    /// </summary>
    public bool Hidden { get; private set; }

    /// <summary>What the adapter tagged the mod with, for search and display. Set through <see cref="SetMetadata"/>.</summary>
    public IReadOnlyList<ModAttribute> Attributes => _attributes;

    /// <summary>
    /// The other mods this one declares it needs, by mod id. They need not be in the repo. Set
    /// through <see cref="SetMetadata"/>.
    /// </summary>
    public IReadOnlyList<ModDependency> Dependencies => _dependencies;

    /// <summary>
    /// Which version of the adapter's reading logic produced <see cref="Attributes"/> and
    /// <see cref="Dependencies"/>. 0 is metadata no adapter has reported, which an empty set alone
    /// cannot say.
    /// </summary>
    public int MetadataRevision { get; private set; }

    public IReadOnlyList<ModImageReference> Images => _images;

    public required DateTimeOffset Created { get; init; }
    public required DateTimeOffset Updated { get; set; }

    /// <summary>
    /// When the retention job will delete this version, or <c>null</c> where it is not scheduled.
    /// Written only by retention - see <see cref="RetentionPolicy"/> - and set together with
    /// <see cref="DeletionReason"/>.
    /// </summary>
    public DateOnly? DeletionScheduledFor { get; private set; }

    /// <summary>Why <see cref="DeletionScheduledFor"/> was set. The schedule stands only while this still holds.</summary>
    public DeletionReason? DeletionReason { get; private set; }


    /// <summary>
    /// Whether a set of references describes a coherent gallery: at most <see cref="MaximumImages"/>,
    /// one icon at most per rendition, and no two images of a kind claiming the same rendition at the
    /// same position. A version's imagery is arrived at by several independent uploaders — the importer,
    /// and any client that opportunistically backfills — so the ordering is only meaningful if it cannot
    /// be self-contradictory.
    /// </summary>
    /// <remarks>
    /// Per rendition rather than outright, because an icon is stored as a thumbnail and a full like
    /// every other image. The uniqueness rule does not subsume it: two icons at different positions
    /// would collide with nothing, and there is no second icon for a position to distinguish.
    /// </remarks>
    public static bool CheckImagesAreValid(IReadOnlyCollection<ModImageReference> images)
    {
        return images.Count <= MaximumImages
            && images.Where(x => x.Kind == ModImageKind.Icon).GroupBy(x => x.Rendition).All(x => x.Count() <= 1)
            && !images.GroupBy(x => (x.Kind, x.Rendition, x.Position)).Any(x => x.Count() > 1);
    }

    /// <summary>
    /// Replaces the whole set rather than adding to it. Imagery is uploaded best-effort after
    /// registration, so it arrives late, in unknown completeness, and possibly more than once when a
    /// client retries or a backfill fires; a replace is the only shape of that which is idempotent.
    /// Call <see cref="CheckImagesAreValid"/> first.
    /// </summary>
    public void SetImages(IReadOnlyCollection<ModImageReference> images, DateTimeOffset timestamp)
    {
        if (!CheckImagesAreValid(images))
        {
            throw new DomainValidationException($"Cannot set images on version '{Id.Value}' of mod '{ModId.Value}'. The set has more than {MaximumImages} images, more than one icon of a rendition, or two images of a kind at the same rendition and position");
        }

        _images.Clear();
        _images.AddRange(images);

        Updated = timestamp;
    }

    /// <summary>
    /// Whether a set of attributes fits what a version holds: at most <see cref="MaximumAttributes"/>,
    /// each within <see cref="ModAttribute.IsValid"/>.
    /// </summary>
    public static bool CheckAttributesAreValid(IReadOnlyCollection<ModAttribute> attributes)
    {
        return attributes.Count <= MaximumAttributes && attributes.All(x => ModAttribute.IsValid(x.Key, x.Value));
    }

    /// <summary>
    /// Whether a set of dependencies fits what a version of <paramref name="modId"/> holds: at most
    /// <see cref="MaximumDependencies"/>, no repeats, and not the mod itself.
    /// </summary>
    public static bool CheckDependenciesAreValid(ModId modId, IReadOnlyCollection<ModId> dependencies)
    {
        return dependencies.Count <= MaximumDependencies
            && dependencies.Distinct().Count() == dependencies.Count
            && !dependencies.Contains(modId);
    }

    /// <summary>
    /// Replaces the attributes and dependencies together, so a repeat gives the same result. Metadata
    /// from an older <paramref name="revision"/> than the stored one is ignored. Call
    /// <see cref="CheckAttributesAreValid"/> and <see cref="CheckDependenciesAreValid"/> first.
    /// </summary>
    public void SetMetadata(
        IReadOnlyCollection<ModAttribute> attributes,
        IReadOnlyCollection<ModId> dependencies,
        int revision,
        DateTimeOffset timestamp)
    {
        if (revision < 0)
        {
            throw new DomainValidationException($"'{revision}' is not a valid metadata revision");
        }

        if (!CheckAttributesAreValid(attributes))
        {
            throw new DomainValidationException($"Cannot set attributes on version '{Id.Value}' of mod '{ModId.Value}'. The set has more than {MaximumAttributes} attributes, or a key or value that is blank or too long");
        }

        if (!CheckDependenciesAreValid(ModId, dependencies))
        {
            throw new DomainValidationException($"Cannot set dependencies on version '{Id.Value}' of mod '{ModId.Value}'. The set has more than {MaximumDependencies} dependencies, a repeat, or the mod itself");
        }

        if (revision < MetadataRevision)
        {
            return;
        }

        _attributes.Clear();
        _attributes.AddRange(attributes);

        _dependencies.Clear();
        _dependencies.AddRange(dependencies.Select(x => new ModDependency(x)));

        MetadataRevision = revision;
        Updated = timestamp;
    }

    /// <summary>Sets the state rather than toggling it, so a repeat gives the same result and changes nothing.</summary>
    public void SetHidden(bool hidden, DateTimeOffset timestamp)
    {
        if (Hidden == hidden)
        {
            return;
        }

        Hidden = hidden;
        Updated = timestamp;
    }
}


/// <summary>
/// A version's identity within its mod, as the mod's own metadata names it. Also a blob path segment,
/// so it follows <see cref="BlobPathSegment"/>.
/// </summary>
public readonly record struct ModVersionId
{
    public ModVersionId(string value)
    {
        if (!IsValid(value))
        {
            throw new DomainValidationException($"'{value}' is not a valid mod version id");
        }

        Value = value;
    }


    public string Value { get; }


    public static bool IsValid(string? value) => BlobPathSegment.IsValid(value);
}
