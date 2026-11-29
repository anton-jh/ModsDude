using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Storage;

namespace ModsDude.Server.Domain.Tests.Mods;

public class ModVersionAttributesTests
{
    private static readonly DateTimeOffset _registered = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _later = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);


    [Fact]
    public void Setting_attributes_replaces_the_set_and_records_the_revision()
    {
        var version = Version([new("kind", "vehicle"), new("brand", "fendt")], revision: 0);

        version.SetAttributes([new("kind", "map")], 1, _later);

        Assert.Equal([("kind", "map")], Pairs(version));
        Assert.Equal(1, version.AttributesRevision);
        Assert.Equal(_later, version.Updated);
    }

    [Fact]
    public void Setting_the_same_attributes_again_gives_the_same_result()
    {
        var version = Version([], revision: 0);

        version.SetAttributes([new("kind", "map"), new("multiplayer", null)], 1, _later);
        version.SetAttributes([new("kind", "map"), new("multiplayer", null)], 1, _later);

        Assert.Equal([("kind", "map"), ("multiplayer", null)], Pairs(version));
        Assert.Equal(1, version.AttributesRevision);
    }

    [Fact]
    public void Attributes_from_an_older_revision_are_ignored()
    {
        var version = Version([new("kind", "map")], revision: 2);

        version.SetAttributes([new("kind", "vehicle")], 1, _later);

        Assert.Equal([("kind", "map")], Pairs(version));
        Assert.Equal(2, version.AttributesRevision);
        Assert.Equal(_registered, version.Updated);
    }

    [Fact]
    public void An_empty_set_is_a_valid_answer()
    {
        var version = Version([new("kind", "map")], revision: 0);

        version.SetAttributes([], 1, _later);

        Assert.Empty(version.Attributes);
        Assert.Equal(1, version.AttributesRevision);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("  ", "x")]
    [InlineData("k23456789012345678901234567890123", null)]
    [InlineData("kind", "v23456789012345678901234567890123")]
    public void A_blank_or_too_long_key_or_value_is_refused(string key, string? value)
    {
        var version = Version([], revision: 0);

        Assert.False(ModVersion.CheckAttributesAreValid([new(key, value)]));
        Assert.Throws<DomainValidationException>(() => version.SetAttributes([new(key, value)], 1, _later));
        Assert.Throws<DomainValidationException>(() => Version([new(key, value)], revision: 0));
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
        Assert.Throws<DomainValidationException>(() => Version([], revision: 0).SetAttributes(overLimit, 1, _later));
    }

    [Fact]
    public void A_negative_revision_is_refused()
    {
        Assert.Throws<DomainValidationException>(() => Version([], revision: 0).SetAttributes([], -1, _later));
        Assert.Throws<DomainValidationException>(() => Version([], revision: -1));
    }


    private static List<(string Key, string? Value)> Pairs(ModVersion version) => [.. version.Attributes.Select(x => (x.Key, x.Value))];

    private static ModVersion Version(IReadOnlyList<ModAttribute> attributes, int revision) => new()
    {
        RepoId = new RepoId(Guid.NewGuid()),
        ModId = new ModId("FS25_TestMod"),
        Id = new ModVersionId("1.0.0"),
        SequenceNumber = 0,
        DisplayName = "Test mod",
        Description = "",
        FileName = "FS25_TestMod.zip",
        ContentHash = new string('a', Sha256Hex.Length),
        SizeBytes = 1024,
        Locked = false,
        Attributes = attributes,
        AttributesRevision = revision,
        Created = _registered,
        Updated = _registered
    };
}
