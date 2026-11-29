namespace ModsDude.Server.Domain.Tags;

/// <summary>
/// Something whose name is told apart from others of the same <see cref="NameKey"/> by a
/// <see cref="FourDigitTag"/>.
/// </summary>
public interface ITagged
{
    /// <summary>What the derived tag is computed from: the identifier as text.</summary>
    string TagSeed { get; }

    NameKey NameKey { get; }

    FourDigitTag Tag { get; }

    /// <param name="tag">One the caller has checked is free under <see cref="NameKey"/>.</param>
    void AssignTag(FourDigitTag tag);
}
