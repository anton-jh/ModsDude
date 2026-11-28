using ModsDude.Server.Domain.Repos;

namespace ModsDude.Server.Domain.Tests.Repos;

public class KnownAdaptersTests
{
    [Theory]
    [InlineData("_farming_simulator@1")]
    [InlineData("_beamng_drive@1")]
    public void A_listed_adapter_is_known(string id)
    {
        Assert.True(KnownAdapters.IsKnown(new AdapterIdentifier(id)));
    }

    [Theory]
    [InlineData("_farming_simulator@2")]
    [InlineData("_farming_simulator")]
    [InlineData("_FARMING_SIMULATOR@1")]
    [InlineData("_farming_simulator@1 ")]
    [InlineData("")]
    [InlineData("_test@1")]
    public void Anything_else_is_unknown(string id)
    {
        Assert.False(KnownAdapters.IsKnown(new AdapterIdentifier(id)));
    }

    [Fact]
    public void The_list_is_sorted_and_has_no_duplicates()
    {
        var ids = KnownAdapters.All.Select(x => x.Value).ToList();

        Assert.Equal(ids.Order(StringComparer.Ordinal).Distinct(), ids);
    }
}
