using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Profiles;

/// <summary>
/// The part of a profile's history read so far: the newest revisions, in one unbroken run, newest first.
/// </summary>
/// <param name="HeadRevision">The revision that was current when the first page was read.</param>
/// <param name="NextCursor">Asks the server for the next older page; <c>null</c> once nothing older remains.</param>
public sealed record ProfileHistory(IReadOnlyList<ProfileRevisionDto> Revisions, int HeadRevision, string? NextCursor)
{
    public bool HasOlder => NextCursor is not null;

    /// <summary>The oldest revision read, or <c>null</c> for a history with none.</summary>
    public int? Oldest => Revisions.Count == 0 ? null : Revisions[^1].Number;

    /// <summary>Adds the next older page below what is already read. The head stays the one first read.</summary>
    public ProfileHistory Append(ProfileHistory older)
        => new([.. Revisions, .. older.Revisions], HeadRevision, older.NextCursor);

    /// <summary>
    /// Whether reading further could not turn up <paramref name="number"/>: what is read goes down to
    /// it or past it, or nothing older remains. A pruned revision is reached without being held.
    /// </summary>
    public bool Reaches(int number) => HasOlder is false || Oldest <= number;
}
