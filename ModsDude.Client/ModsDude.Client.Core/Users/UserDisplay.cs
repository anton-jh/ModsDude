using ModsDude.Client.Core.ModsDudeServer.Generated;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ModsDude.Client.Core.Users;

/// <summary>
/// How a user is drawn: their own name, an avatar colour that is theirs everywhere, and a tag shown
/// only where the list they are in actually needs it. The server keeps tags unique per
/// <see cref="NameKey"/>, so every user this marks ambiguous has a tag of their own.
/// </summary>
/// <remarks>
/// Ambiguity is a property of the list, not of the person, so it is decided here at the moment of
/// rendering rather than baked into anybody's name. A repo where no two members share a name never
/// shows a tag at all; one where two Antons meet shows the tag on <i>both</i> of them, because
/// neither of them is the Anton and the other one the duplicate.
/// </remarks>
public static class UserDisplay
{
    /// <summary>
    /// The ids of the users in <paramref name="users"/> who share their display name with somebody
    /// else in the same set - the only ones whose tag is worth the space.
    /// </summary>
    public static IReadOnlySet<string> FindAmbiguous(IEnumerable<UserDto> users)
    {
        return users
            .GroupBy(x => NameKey(x.DisplayName), StringComparer.Ordinal)
            .Where(x => x.Count() > 1)
            .SelectMany(x => x)
            .Select(x => x.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The form two names are compared in: compatibility normalised, then upper-cased without regard
    /// to culture. The same key the server keeps tags unique by.
    /// </summary>
    public static string NameKey(string name)
    {
        return name.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
    }

    /// <summary>
    /// The avatar colour for a user id, as a hex string WPF can bind straight onto a brush.
    /// </summary>
    /// <remarks>
    /// Seeded from the id - SHA-256, first four bytes big-endian, mod 10000 - so it never changes,
    /// whatever happens to the name or tag. Hues are walked by the golden angle so that neighbouring
    /// seeds land far apart on the wheel, and saturation and lightness are fixed at a pair that
    /// carries white text on a dark card.
    /// </remarks>
    public static string ColorFor(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        var index = BinaryPrimitives.ReadUInt32BigEndian(hash) % 10000;

        return FromHsl(index * 137.508 % 360, 0.52, 0.58);
    }

    /// <summary>The single character drawn on the avatar. A name that is all punctuation gets none.</summary>
    public static string InitialFor(string displayName)
    {
        foreach (var rune in displayName.Trim().EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                return Rune.ToUpper(rune, CultureInfo.CurrentCulture).ToString();
            }
        }

        return string.Empty;
    }


    private static string FromHsl(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var secondary = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var offset = lightness - chroma / 2;

        var (red, green, blue) = hue switch
        {
            < 60 => (chroma, secondary, 0d),
            < 120 => (secondary, chroma, 0d),
            < 180 => (0d, chroma, secondary),
            < 240 => (0d, secondary, chroma),
            < 300 => (secondary, 0d, chroma),
            _ => (chroma, 0d, secondary)
        };

        return $"#{ToByte(red + offset):X2}{ToByte(green + offset):X2}{ToByte(blue + offset):X2}";
    }

    private static int ToByte(double value)
    {
        return (int)Math.Round(Math.Clamp(value, 0, 1) * 255);
    }
}
