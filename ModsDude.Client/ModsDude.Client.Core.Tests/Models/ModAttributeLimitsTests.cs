using ModsDude.Client.Core.Models;
using ServerAttribute = ModsDude.Server.Domain.Mods.ModAttribute;
using ServerVersion = ModsDude.Server.Domain.Mods.ModVersion;

namespace ModsDude.Client.Core.Tests.Models;

public class ModAttributeLimitsTests
{
    [Fact]
    public void The_limits_are_the_servers()
    {
        Assert.Equal(ServerAttribute.MaximumKeyLength, ModAttributeLimits.MaximumKeyLength);
        Assert.Equal(ServerAttribute.MaximumValueLength, ModAttributeLimits.MaximumValueLength);
        Assert.Equal(ServerVersion.MaximumAttributes, ModAttributeLimits.MaximumAttributes);
    }

    [Fact]
    public void Long_keys_and_values_are_cut_to_the_limit()
    {
        var fitted = ModAttributeLimits.Fit([new(new string('k', 40), new string('v', 50))]);

        Assert.Equal([new ModAttribute(new string('k', 32), new string('v', 32))], fitted);
    }

    [Fact]
    public void A_cut_never_splits_a_surrogate_pair()
    {
        var value = new string('v', 31) + "😀";

        var fitted = Assert.Single(ModAttributeLimits.Fit([new("kind", value)]));

        Assert.Equal(new string('v', 31), fitted.Value);
    }

    [Fact]
    public void Only_the_first_attributes_up_to_the_limit_are_kept_in_order()
    {
        var attributes = Enumerable.Range(0, 40).Select(x => new ModAttribute("brand", $"b{x}")).ToList();

        var fitted = ModAttributeLimits.Fit(attributes);

        Assert.Equal(attributes.Take(32), fitted);
    }

    [Fact]
    public void Blank_keys_and_repeats_are_dropped_even_where_a_cut_makes_the_repeat()
    {
        var fitted = ModAttributeLimits.Fit(
        [
            new("", "x"),
            new("brand", new string('a', 32) + "1"),
            new("brand", new string('a', 32) + "2"),
            new("multiplayer", null)
        ]);

        Assert.Equal([new ModAttribute("brand", new string('a', 32)), new ModAttribute("multiplayer", null)], fitted);
    }

    [Fact]
    public void A_fitted_set_is_one_the_server_takes()
    {
        var fitted = ModAttributeLimits.Fit(Enumerable.Range(0, 50).Select(x => new ModAttribute(new string('k', 40) + x, new string('v', 40))));

        Assert.True(ServerVersion.CheckAttributesAreValid([.. fitted.Select(x => new ServerAttribute(x.Key, x.Value))]));
    }
}
