namespace ModsDude.Client.Core.Models;

/// <summary>
/// What a mod version may carry in attributes, the same limits the server holds a version to. Every
/// set an adapter reads goes through <see cref="Fit"/> before anything shows or sends it.
/// </summary>
public static class ModAttributeLimits
{
    public const int MaximumKeyLength = 32;
    public const int MaximumValueLength = 32;
    public const int MaximumAttributes = 32;


    /// <summary>
    /// Truncates keys and values, drops blank keys and repeats, and keeps the first
    /// <see cref="MaximumAttributes"/> in the adapter's order.
    /// </summary>
    public static IReadOnlyList<ModAttribute> Fit(IEnumerable<ModAttribute> attributes)
    {
        return [.. attributes
            .Where(x => !string.IsNullOrWhiteSpace(x.Key))
            .Select(x => new ModAttribute(Truncate(x.Key, MaximumKeyLength), x.Value is null ? null : Truncate(x.Value, MaximumValueLength)))
            .Distinct()
            .Take(MaximumAttributes)];
    }


    /// <summary>Never cuts a surrogate pair in half, which would leave text no database takes.</summary>
    private static string Truncate(string text, int maximumLength)
    {
        if (text.Length <= maximumLength)
        {
            return text;
        }

        var length = char.IsHighSurrogate(text[maximumLength - 1]) ? maximumLength - 1 : maximumLength;

        return text[..length];
    }
}
