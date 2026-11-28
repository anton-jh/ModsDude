using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Tags;

namespace ModsDude.Server.Domain.Tests.Tags;

public class FourDigitTagTests
{
    private const string _seed = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";


    [Fact]
    public void Deriving_is_stable()
    {
        Assert.Equal(new FourDigitTag("0394"), FourDigitTag.Derive(_seed));
        Assert.Equal(new FourDigitTag("7340"), FourDigitTag.Derive("dev-user"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("123")]
    [InlineData("12345")]
    [InlineData("12a4")]
    [InlineData("١٢٣٤")]
    public void Only_four_ascii_digits_are_a_tag(string value)
    {
        Assert.Throws<DomainValidationException>(() => new FourDigitTag(value));
    }

    [Fact]
    public void The_current_tag_is_kept_while_it_is_free()
    {
        var current = new FourDigitTag("1234");

        Assert.Equal(current, FourDigitTag.Choose(_seed, current, new HashSet<FourDigitTag> { new("0394") }));
    }

    [Fact]
    public void A_taken_current_tag_falls_back_to_the_derived_one()
    {
        var current = new FourDigitTag("1234");

        Assert.Equal(FourDigitTag.Derive(_seed), FourDigitTag.Choose(_seed, current, new HashSet<FourDigitTag> { current }));
    }

    [Fact]
    public void A_taken_derived_tag_falls_back_to_one_derived_further()
    {
        var derived = FourDigitTag.Derive(_seed);

        var chosen = FourDigitTag.Choose(_seed, derived, new HashSet<FourDigitTag> { derived });

        Assert.Equal(FourDigitTag.Derive(_seed + "#1"), chosen);
    }

    [Fact]
    public void The_choice_is_deterministic()
    {
        var taken = new HashSet<FourDigitTag> { FourDigitTag.Derive(_seed), FourDigitTag.Derive(_seed + "#1") };

        Assert.Equal(
            FourDigitTag.Choose(_seed, FourDigitTag.Derive(_seed), taken),
            FourDigitTag.Choose(_seed, FourDigitTag.Derive(_seed), taken));
    }

    [Fact]
    public void The_last_free_tag_is_found()
    {
        var taken = Enumerable.Range(0, 10000).Where(x => x != 4321).Select(x => new FourDigitTag(x.ToString("D4"))).ToHashSet();

        Assert.Equal(new FourDigitTag("4321"), FourDigitTag.Choose(_seed, FourDigitTag.Derive(_seed), taken));
    }

    [Fact]
    public void Nothing_is_chosen_when_every_tag_is_taken()
    {
        var taken = Enumerable.Range(0, 10000).Select(x => new FourDigitTag(x.ToString("D4"))).ToHashSet();

        Assert.Null(FourDigitTag.Choose(_seed, FourDigitTag.Derive(_seed), taken));
    }
}
