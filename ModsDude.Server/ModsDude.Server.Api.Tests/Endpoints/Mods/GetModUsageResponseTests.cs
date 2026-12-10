using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;
using static ModsDude.Server.Api.Endpoints.Mods.GetModUsageV1Endpoint;

namespace ModsDude.Server.Api.Tests.Endpoints.Mods;

public class GetModUsageResponseTests
{
    private static readonly ProfileId _first = new(Guid.Parse("00000000-0000-0000-0000-000000000001"));
    private static readonly ProfileId _second = new(Guid.Parse("00000000-0000-0000-0000-000000000002"));
    private static readonly ProfileId _third = new(Guid.Parse("00000000-0000-0000-0000-000000000003"));


    [Fact]
    public void Each_profile_is_listed_once_in_id_order_and_rows_point_into_the_list()
    {
        var response = GetModUsageResponse.From(
            [
                Usage("a", [_third, _first], past: 0),
                Usage("b", [_second, _third], past: 2)
            ],
            nextCursor: "next");

        Assert.Equal([_first.Value, _second.Value, _third.Value], response.Profiles);
        Assert.Equal([0, 2], response.Usage[0].HeadProfiles);
        Assert.Equal([1, 2], response.Usage[1].HeadProfiles);
        Assert.Equal(2, response.Usage[1].PastProfileCount);
        Assert.Equal("next", response.NextCursor);
    }

    [Fact]
    public void A_version_only_older_revisions_pin_points_at_no_profile()
    {
        var response = GetModUsageResponse.From([Usage("a", [], past: 1)], nextCursor: null);

        Assert.Empty(response.Profiles);
        Assert.Empty(Assert.Single(response.Usage).HeadProfiles);
    }


    private static ModVersionUsage Usage(string modId, IReadOnlyList<ProfileId> head, int past)
        => new(new ModId(modId), new ModVersionId("1.0.0"), head, past);
}
