using ModsDude.Server.Domain.Tags;

namespace ModsDude.Server.Domain.Tests.Tags;

public class NameKeyTests
{
    [Theory]
    [InlineData("Anton", "anton")]
    [InlineData("ＡＮＴＯＮ", "Anton")]
    [InlineData("ﬁne", "FINE")]
    [InlineData("e\u0301", "É")]
    public void Names_a_reader_cannot_tell_apart_share_a_key(string first, string second)
    {
        Assert.Equal(NameKey.For(first), NameKey.For(second));
    }

    [Fact]
    public void Different_names_have_different_keys()
    {
        Assert.NotEqual(NameKey.For("Anton"), NameKey.For("Antons"));
    }
}
