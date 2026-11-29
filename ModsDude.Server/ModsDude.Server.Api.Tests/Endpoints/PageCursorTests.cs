using ModsDude.Server.Api.Endpoints;

namespace ModsDude.Server.Api.Tests.Endpoints;

public class PageCursorTests
{
    private sealed record Key(DateTimeOffset TakenAt, Guid Id);


    [Fact]
    public void A_cursor_reads_back_as_the_key_it_was_made_from()
    {
        var key = new Key(new DateTimeOffset(2026, 3, 1, 18, 0, 0, TimeSpan.Zero).AddTicks(10), Guid.NewGuid());

        Assert.True(PageCursor.TryDecode<Key>(PageCursor.Encode(key), out var decoded));
        Assert.Equal(key, decoded);
        Assert.Equal(TimeSpan.Zero, decoded.TakenAt.Offset);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("MTA")]
    [InlineData("e30")]
    [InlineData("bnVsbA")]
    public void Anything_else_is_not_a_cursor(string cursor)
    {
        // "MTA" is 10, "e30" is {}, "bnVsbA" is null: valid JSON, but not a key.
        Assert.False(PageCursor.TryDecode<Key>(cursor, out _));
    }
}
