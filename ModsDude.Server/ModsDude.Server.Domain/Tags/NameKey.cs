using System.Text;

namespace ModsDude.Server.Domain.Tags;

/// <summary>
/// The form two names are compared in when deciding whether they need different tags: compatibility
/// normalised, then upper-cased without regard to culture. Clients group names by the same key.
/// </summary>
public readonly record struct NameKey(string Value)
{
    public static NameKey For(string name)
    {
        return new(name.Normalize(NormalizationForm.FormKC).ToUpperInvariant());
    }

    public override string ToString() => Value;
}
