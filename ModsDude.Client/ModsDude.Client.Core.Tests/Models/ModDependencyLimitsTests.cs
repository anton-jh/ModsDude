using ModsDude.Client.Core.Models;
using ServerVersion = ModsDude.Server.Domain.Mods.ModVersion;

namespace ModsDude.Client.Core.Tests.Models;

public class ModDependencyLimitsTests
{
    [Fact]
    public void The_limit_is_the_servers()
    {
        Assert.Equal(ServerVersion.MaximumDependencies, ModDependencyLimits.MaximumDependencies);
    }

    [Fact]
    public void Fitting_drops_the_mod_itself_and_repeats_and_sorts_by_id()
    {
        var fitted = ModDependencyLimits.Fit(Key("self"), [Key("b"), Key("self"), Key("a"), Key("b")]);

        Assert.Equal([Key("a"), Key("b")], fitted);
    }

    [Fact]
    public void Fitting_keeps_the_first_ids_up_to_the_limit()
    {
        var many = Enumerable.Range(0, ModDependencyLimits.MaximumDependencies + 10).Select(x => Key($"mod_{x:D4}")).Reverse();

        var fitted = ModDependencyLimits.Fit(Key("self"), many);

        Assert.Equal(ModDependencyLimits.MaximumDependencies, fitted.Count);
        Assert.Equal(Key("mod_0000"), fitted[0]);
    }


    private static ModKey Key(string value) => ModKey.From(value);
}
