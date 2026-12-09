using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Storage;

namespace ModsDude.Server.Domain.Tests.Mods;

public class ModVersionMetadataTests
{
    private static readonly DateTimeOffset _registered = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _later = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ModId _self = new("fs25_testmod");


    [Fact]
    public void A_new_version_has_no_metadata_and_revision_0()
    {
        var version = Version();

        Assert.Empty(version.Attributes);
        Assert.Empty(version.Dependencies);
        Assert.Equal(0, version.MetadataRevision);
    }

    [Fact]
    public void Setting_metadata_replaces_both_sets_and_records_the_revision()
    {
        var version = Version();
        version.SetMetadata([new("kind", "vehicle"), new("brand", "fendt")], [Mod("fs25_a")], 0, _registered);

        version.SetMetadata([new("kind", "map")], [Mod("fs25_b"), Mod("fs25_c")], 1, _later);

        Assert.Equal([("kind", "map")], Pairs(version));
        Assert.Equal(["fs25_b", "fs25_c"], Dependencies(version));
        Assert.Equal(1, version.MetadataRevision);
        Assert.Equal(_later, version.Updated);
    }

    [Fact]
    public void Setting_the_same_metadata_again_gives_the_same_result()
    {
        var version = Version();

        version.SetMetadata([new("kind", "map"), new("multiplayer", null)], [Mod("fs25_a")], 1, _later);
        version.SetMetadata([new("kind", "map"), new("multiplayer", null)], [Mod("fs25_a")], 1, _later);

        Assert.Equal([("kind", "map"), ("multiplayer", null)], Pairs(version));
        Assert.Equal(["fs25_a"], Dependencies(version));
        Assert.Equal(1, version.MetadataRevision);
    }

    [Fact]
    public void Metadata_from_an_older_revision_is_ignored()
    {
        var version = Version();
        version.SetMetadata([new("kind", "map")], [Mod("fs25_a")], 2, _registered);

        version.SetMetadata([new("kind", "vehicle")], [], 1, _later);

        Assert.Equal([("kind", "map")], Pairs(version));
        Assert.Equal(["fs25_a"], Dependencies(version));
        Assert.Equal(2, version.MetadataRevision);
        Assert.Equal(_registered, version.Updated);
    }

    [Fact]
    public void Empty_sets_are_a_valid_answer()
    {
        var version = Version();
        version.SetMetadata([new("kind", "map")], [Mod("fs25_a")], 0, _registered);

        version.SetMetadata([], [], 1, _later);

        Assert.Empty(version.Attributes);
        Assert.Empty(version.Dependencies);
        Assert.Equal(1, version.MetadataRevision);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("  ", "x")]
    [InlineData("k23456789012345678901234567890123", null)]
    [InlineData("kind", "v23456789012345678901234567890123")]
    public void A_blank_or_too_long_key_or_value_is_refused(string key, string? value)
    {
        Assert.False(ModVersion.CheckAttributesAreValid([new(key, value)]));
        Assert.Throws<DomainValidationException>(() => Version().SetMetadata([new(key, value)], [], 1, _later));
    }

    [Fact]
    public void Keys_and_values_at_the_limit_are_valid()
    {
        Assert.True(ModVersion.CheckAttributesAreValid([new(new string('k', ModAttribute.MaximumKeyLength), new string('v', ModAttribute.MaximumValueLength))]));
    }

    [Fact]
    public void More_attributes_than_the_limit_are_refused()
    {
        var atLimit = Enumerable.Range(0, ModVersion.MaximumAttributes).Select(x => new ModAttribute("brand", $"b{x}")).ToList();
        var overLimit = atLimit.Append(new ModAttribute("brand", "one-more")).ToList();

        Assert.True(ModVersion.CheckAttributesAreValid(atLimit));
        Assert.False(ModVersion.CheckAttributesAreValid(overLimit));
        Assert.Throws<DomainValidationException>(() => Version().SetMetadata(overLimit, [], 1, _later));
    }

    [Fact]
    public void More_dependencies_than_the_limit_are_refused()
    {
        var atLimit = Enumerable.Range(0, ModVersion.MaximumDependencies).Select(x => Mod($"fs25_dep{x}")).ToList();
        var overLimit = atLimit.Append(Mod("fs25_one_more")).ToList();

        Assert.True(ModVersion.CheckDependenciesAreValid(_self, atLimit));
        Assert.False(ModVersion.CheckDependenciesAreValid(_self, overLimit));
        Assert.Throws<DomainValidationException>(() => Version().SetMetadata([], overLimit, 1, _later));
    }

    [Fact]
    public void A_repeated_dependency_is_refused()
    {
        List<ModId> repeated = [Mod("fs25_a"), Mod("fs25_a")];

        Assert.False(ModVersion.CheckDependenciesAreValid(_self, repeated));
        Assert.Throws<DomainValidationException>(() => Version().SetMetadata([], repeated, 1, _later));
    }

    [Fact]
    public void A_dependency_on_the_mod_itself_is_refused()
    {
        Assert.False(ModVersion.CheckDependenciesAreValid(_self, [_self]));
        Assert.Throws<DomainValidationException>(() => Version().SetMetadata([], [_self], 1, _later));
    }

    [Fact]
    public void Invalid_metadata_changes_nothing_even_from_an_older_revision()
    {
        var version = Version();
        version.SetMetadata([], [Mod("fs25_a")], 2, _registered);

        Assert.Throws<DomainValidationException>(() => version.SetMetadata([], [_self], 1, _later));
        Assert.Equal(["fs25_a"], Dependencies(version));
    }

    [Fact]
    public void A_negative_revision_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => Version().SetMetadata([], [], -1, _later));
    }


    private static ModId Mod(string value) => new(value);

    private static List<(string Key, string? Value)> Pairs(ModVersion version) => [.. version.Attributes.Select(x => (x.Key, x.Value))];

    private static List<string> Dependencies(ModVersion version) => [.. version.Dependencies.Select(x => x.ModId.Value)];

    private static ModVersion Version() => new()
    {
        RepoId = new RepoId(Guid.NewGuid()),
        ModId = _self,
        Id = new ModVersionId("1.0.0"),
        SequenceNumber = 0,
        DisplayName = "Test mod",
        Description = "",
        FileName = "FS25_TestMod.zip",
        ContentHash = new string('a', Sha256Hex.Length),
        SizeBytes = 1024,
        Locked = false,
        Created = _registered,
        Updated = _registered
    };
}
