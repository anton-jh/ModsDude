using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Users;

namespace ModsDude.Client.Core.Tests.Users;

public class UserDisplayTests
{
    [Fact]
    public void Nobody_is_ambiguous_when_every_name_is_different()
    {
        var ambiguous = UserDisplay.FindAmbiguous([
            User("a", "Anton"),
            User("b", "Bertil")
        ]);

        Assert.Empty(ambiguous);
    }

    [Fact]
    public void Both_of_two_users_sharing_a_name_are_ambiguous()
    {
        var ambiguous = UserDisplay.FindAmbiguous([
            User("a", "Anton"),
            User("b", "Anton"),
            User("c", "Bertil")
        ]);

        Assert.Equal(["a", "b"], ambiguous.Order());
    }

    [Fact]
    public void A_name_that_differs_only_in_case_is_still_the_same_name_to_a_reader()
    {
        var ambiguous = UserDisplay.FindAmbiguous([
            User("a", "Anton"),
            User("b", "anton")
        ]);

        Assert.Equal(2, ambiguous.Count);
    }

    [Theory]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301", "#5CCCC8")]
    [InlineData("0b6e4c2a-8d1f-4e5b-9c3a-7f2d1e0a9b8c", "#5C76CC")]
    [InlineData("auth0|5f7c8ec7c33c6c004bbafe82", "#6E5CCC")]
    [InlineData("dev-user", "#5C71CC")]
    public void A_colour_is_the_one_the_derived_tag_used_to_give(string userId, string expected)
    {
        Assert.Equal(expected, UserDisplay.ColorFor(userId));
    }

    [Fact]
    public void A_colour_is_a_hex_triplet()
    {
        var color = UserDisplay.ColorFor("4821");

        Assert.Equal(7, color.Length);
        Assert.StartsWith("#", color);
    }

    [Fact]
    public void Names_with_the_same_key_are_ambiguous()
    {
        var ambiguous = UserDisplay.FindAmbiguous([
            User("a", "ＡＮＴＯＮ"),
            User("b", "anton")
        ]);

        Assert.Equal(2, ambiguous.Count);
    }

    [Theory]
    [InlineData("Anton")]
    [InlineData("ＡＮＴＯＮ")]
    [InlineData("Öystein")]
    [InlineData("ﬁne")]
    [InlineData("İstanbul")]
    public void The_name_key_is_the_one_the_server_keeps_tags_unique_by(string name)
    {
        Assert.Equal(ModsDude.Server.Domain.Tags.NameKey.For(name).Value, UserDisplay.NameKey(name));
    }

    [Theory]
    [InlineData("anton", "A")]
    [InlineData("  öystein", "Ö")]
    [InlineData("7 of nine", "7")]
    [InlineData("...", "")]
    [InlineData("", "")]
    public void The_avatar_carries_the_first_thing_in_the_name_worth_drawing(string name, string expected)
    {
        Assert.Equal(expected, UserDisplay.InitialFor(name));
    }


    private static UserDto User(string id, string displayName)
    {
        return new UserDto()
        {
            Id = id,
            DisplayName = displayName,
            Tag = "0000"
        };
    }
}
