using ModsDude.Client.Core.Imagery;
using ModsDude.Client.Core.Models;
using ServerVersion = ModsDude.Server.Domain.Mods.ModVersion;

namespace ModsDude.Client.Core.Tests.Imagery;

public class ModImageLimitsTests
{
    [Fact]
    public void The_limit_is_the_servers()
    {
        Assert.Equal(ServerVersion.MaximumImages, ModImageLimits.MaximumReferences);
    }

    [Fact]
    public void A_large_gallery_under_the_limit_is_kept_whole()
    {
        var images = Images(234);

        Assert.Equal(images, ModImageLimits.FitImages(Image("icon"), images));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_gallery_over_the_limit_keeps_its_first_images_and_fills_the_limit(bool hasIcon)
    {
        var icon = hasIcon ? Image("icon") : null;
        var images = Images(ModImageLimits.MaximumReferences);

        var fitted = ModImageLimits.FitImages(icon, images);

        Assert.Equal(images.Take(fitted.Count), fitted);
        Assert.Equal(
            ModImageLimits.MaximumReferences,
            (fitted.Count + (hasIcon ? 1 : 0)) * ModImageRenditions.All.Count);
    }


    private static List<ModImage> Images(int count) => [.. Enumerable.Range(0, count).Select(x => Image($"store_{x}"))];

    private static ModImage Image(string name) => new(name, name, _ => Task.FromResult(Array.Empty<byte>()));
}
