using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Domain.Mods;
using static ModsDude.Server.Api.ErrorHandling.Problems;

namespace ModsDude.Server.Api.Tests.Dtos;

public class ModMetadataDtoTests
{
    private static readonly ModId _modId = new("fs25_tractor");
    private static readonly ModVersionId _versionId = new("1.0.0");


    [Fact]
    public void Valid_metadata_passes_and_converts()
    {
        var metadata = new ModMetadataDto([new("kind", "vehicle")], ["fs25_b", "fs25_a"], 2);

        Assert.Null(metadata.Check(_modId, _versionId));
        Assert.Equal([("kind", "vehicle")], metadata.ToAttributes().Select(x => (x.Key, x.Value)));
        Assert.Equal(["fs25_b", "fs25_a"], metadata.ToDependencies().Select(x => x.Value));
    }

    [Fact]
    public void Missing_sets_count_as_empty()
    {
        var metadata = new ModMetadataDto(null!, null!, 0);

        Assert.Null(metadata.Check(_modId, _versionId));
        Assert.Empty(metadata.ToAttributes());
        Assert.Empty(metadata.ToDependencies());
    }

    [Fact]
    public void A_negative_revision_is_its_own_problem()
    {
        Assert.Equal(ProblemType.InvalidModMetadataRevision, new ModMetadataDto([], [], -1).Check(_modId, _versionId)?.Type);
    }

    [Fact]
    public void Invalid_attributes_are_their_own_problem()
    {
        Assert.Equal(ProblemType.InvalidModAttributes, new ModMetadataDto([new(" ", null)], [], 1).Check(_modId, _versionId)?.Type);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("fs25_tractor")]
    public void An_invalid_dependency_or_the_mod_itself_is_refused(string dependency)
    {
        Assert.Equal(ProblemType.InvalidModDependencies, new ModMetadataDto([], [dependency], 1).Check(_modId, _versionId)?.Type);
    }

    [Fact]
    public void A_repeated_dependency_is_refused()
    {
        Assert.Equal(ProblemType.InvalidModDependencies, new ModMetadataDto([], ["fs25_a", "fs25_a"], 1).Check(_modId, _versionId)?.Type);
    }
}
