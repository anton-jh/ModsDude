using ModsDude.Server.Domain.Exceptions;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ModsDude.Server.Domain.Tags;

/// <summary>
/// Four digits that tell two things of the same name apart at the point of display. Unique per
/// <see cref="NameKey"/>, which the database enforces.
/// </summary>
/// <remarks>
/// A tag starts as the digits derived from the identifier, so it is not tied to the order things were
/// created in and survives a rename while it stays free. Nothing looks anything up by one.
/// </remarks>
public readonly record struct FourDigitTag
{
    private const int _modulus = 10000;
    private const int _hashedAlternatives = 20;


    public FourDigitTag(string value)
    {
        if (value is not { Length: 4 } || !value.All(char.IsAsciiDigit))
        {
            throw new DomainValidationException($"'{value}' is not a four-digit tag.");
        }

        Value = value;
    }


    public string Value { get; }


    public static FourDigitTag Derive(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));

        return FromNumber(BinaryPrimitives.ReadUInt32BigEndian(hash) % _modulus);
    }

    /// <summary>
    /// The first free tag of: <paramref name="current"/>, the one derived from <paramref name="seed"/>,
    /// a few more derived from it, then the lowest free number. Null when every tag is taken.
    /// </summary>
    public static FourDigitTag? Choose(string seed, FourDigitTag current, IReadOnlySet<FourDigitTag> taken)
    {
        foreach (var candidate in CandidatesFor(seed, current))
        {
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public override string ToString() => Value;


    private static IEnumerable<FourDigitTag> CandidatesFor(string seed, FourDigitTag current)
    {
        yield return current;
        yield return Derive(seed);

        for (var attempt = 1; attempt <= _hashedAlternatives; attempt++)
        {
            yield return Derive(string.Create(CultureInfo.InvariantCulture, $"{seed}#{attempt}"));
        }

        for (var number = 0u; number < _modulus; number++)
        {
            yield return FromNumber(number);
        }
    }

    private static FourDigitTag FromNumber(uint number)
    {
        return new(number.ToString("D4", CultureInfo.InvariantCulture));
    }
}
