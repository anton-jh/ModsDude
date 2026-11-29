using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Domain.Profiles;

/// <summary>
/// A named mod list inside a repo. What it pins lives on its <see cref="ProfileRevision"/>s; this
/// holds the identity, the name, and which revision is current.
/// </summary>
/// <remarks>
/// The head is a scalar rather than a collection, and there is no navigation to the revisions at
/// all. A profile's history is hundreds of thousands of pin rows at the volumes this targets,
/// and every load of a profile - to rename it, to delete it, to check a name - would drag it in.
/// Revisions are queried through their own set; this row only ever says which one is current.
/// </remarks>
public class Profile(
    RepoId repoId,
    ProfileName name,
    DateTimeOffset created,
    ProfileCreateRequestId createRequestId)
    : IArchivable
{
    public ProfileId Id { get; init; } = new(Guid.NewGuid());
    public RepoId RepoId { get; } = repoId;

    /// <summary>The request that created it, unique within the repo, so a repeat finds it instead of making another.</summary>
    public ProfileCreateRequestId CreateRequestId { get; private set; } = createRequestId;

    public ProfileName Name { get; private set; } = name;

    /// <summary>
    /// Counts changes to its name and to whether it is archived. A concurrency token, and what a client
    /// sends back to say which version its change was made against.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>
    /// Counts changes to its ignore list - the mods it ignores and the versions it dismisses - which has
    /// its own editor, so a rename does not make an ignore list change look stale, nor the other way round.
    /// </summary>
    public int IgnoredVersion { get; private set; }
    public DateTimeOffset Created { get; } = created;

    /// <summary>
    /// The revision a read means when it does not say, and the only one a write may produce a
    /// successor to. <see cref="RevisionNumber.None"/> until the profile is given its first
    /// revision, which happens in the same transaction that creates it.
    /// </summary>
    public RevisionNumber HeadRevision { get; private set; } = RevisionNumber.None;

    /// <inheritdoc cref="IArchivable.ArchivedAt"/>
    public DateTimeOffset? ArchivedAt { get; private set; }

    public bool IsArchived => ArchivedAt is not null;


    /// <summary>
    /// Puts the profile away. It keeps its history, its revisions stay reproducible, and anything
    /// following it - an instance, a savegame - goes on following it; it is only out of the lists.
    /// Idempotent, and it does not restamp.
    /// </summary>
    public void Rename(ProfileName name)
    {
        if (Name == name)
        {
            return;
        }

        Name = name;
        Version++;
    }

    /// <summary>Records that its ignore list was replaced.</summary>
    public void NoteIgnoredReplaced()
    {
        IgnoredVersion++;
    }

    public void Archive(DateTimeOffset now)
    {
        if (ArchivedAt is not null)
        {
            return;
        }

        ArchivedAt = now;
        Version++;
    }

    /// <summary>
    /// Brings it back, optionally under a new name - which is how a clash with a live profile is
    /// resolved, since an archived one gave up its name when it was archived.
    /// </summary>
    /// <remarks>Refused for one that is not archived, whose rename is a rename and checks the version it was made against.</remarks>
    public void Restore(ProfileName? name = null)
    {
        if (ArchivedAt is null)
        {
            throw new DomainValidationException($"Cannot restore profile '{Id.Value}', which is not archived.");
        }

        if (name is ProfileName renamed)
        {
            Name = renamed;
        }

        ArchivedAt = null;
        Version++;
    }


    /// <summary>
    /// Snapshots <paramref name="pins"/> as the profile's new head.
    /// </summary>
    /// <param name="previousPins">What the current head pins, for the summary and the added dates.</param>
    /// <remarks>
    /// The one way a profile's mod list ever changes, and the same call behind all three of the
    /// things that change it: saving, restoring an older revision, and copying one into a profile
    /// branched off this one. They differ only in where the pins came from, which is what
    /// <paramref name="origin"/> records.
    /// </remarks>
    public ProfileRevision CreateRevision(
        IReadOnlyCollection<ProfileModPin> pins,
        IReadOnlyCollection<ProfileModPin> previousPins,
        UserId createdBy,
        DateTimeOffset now,
        string? label = null,
        ProfileRevisionOrigin origin = ProfileRevisionOrigin.Saved,
        ProfileId? sourceProfileId = null,
        RevisionNumber? sourceRevision = null)
    {
        var number = HeadRevision.Next();

        var revision = new ProfileRevision(
            RepoId,
            Id,
            number,
            pins,
            previousPins,
            createdBy,
            now,
            label,
            origin,
            sourceProfileId,
            sourceRevision);

        HeadRevision = number;

        return revision;
    }
}

public readonly record struct ProfileId(Guid Value);
/// <summary>A profile's name, unique within its repo. See <see cref="NameRule"/>.</summary>
public readonly record struct ProfileName
{
    public ProfileName(string value)
    {
        Value = NameRule.Validated(value, "profile");
    }


    public string Value { get; }

    public override string ToString() => Value;
}
public readonly record struct ProfileCreateRequestId(Guid Value);
