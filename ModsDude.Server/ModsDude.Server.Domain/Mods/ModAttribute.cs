namespace ModsDude.Server.Domain.Mods;

public class ModAttribute(
    string key,
    string? value = null)
{
    public const int MaximumKeyLength = 32;
    public const int MaximumValueLength = 32;


    public string Key { get; init; } = key;
    public string? Value { get; init; } = value;


    public static bool IsValid(string? key, string? value)
    {
        return !string.IsNullOrWhiteSpace(key)
            && key.Length <= MaximumKeyLength
            && (value is null || value.Length <= MaximumValueLength);
    }
}
