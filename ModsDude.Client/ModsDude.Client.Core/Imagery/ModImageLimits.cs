using ModsDude.Client.Core.Models;

namespace ModsDude.Client.Core.Imagery;

/// <summary>
/// How many images a mod version may carry, the same limit the server holds a version to. The server
/// refuses a larger set whole, so a set goes through <see cref="FitImages"/> before anything is
/// derived from it or uploaded.
/// </summary>
public static class ModImageLimits
{
    /// <summary>Counted in references, so every image counts once per rendition.</summary>
    public const int MaximumReferences = 1000;


    /// <summary>The first images, in the adapter's order, that fit next to the icon.</summary>
    public static IReadOnlyList<ModImage> FitImages(ModImage? icon, IReadOnlyList<ModImage> images)
    {
        var maximumImages = MaximumReferences / ModImageRenditions.All.Count;

        return [.. images.Take(icon is null ? maximumImages : maximumImages - 1)];
    }
}
