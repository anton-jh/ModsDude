using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Domain.Tests.Users;

public class UserTests
{
    private static readonly DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);


    [Fact]
    public void A_new_user_starts_with_the_tag_derived_from_their_id()
    {
        var user = CreateUser();

        Assert.Equal(FourDigitTag.Derive(user.Id.Value), user.Tag);
        Assert.Equal(NameKey.For(user.DisplayName.Value), user.NameKey);
    }

    [Fact]
    public void Renaming_changes_the_name_key_and_keeps_the_tag()
    {
        var user = CreateUser();
        var tag = user.Tag;

        user.Rename(new DisplayName("Bertil"), _now);

        Assert.Equal(new NameKey("BERTIL"), user.NameKey);
        Assert.Equal(tag, user.Tag);
    }

    [Fact]
    public void A_new_user_is_not_blocked()
    {
        var user = CreateUser();

        Assert.False(user.IsBlocked);
        Assert.Null(user.BlockedAt);
    }

    [Fact]
    public void Blocking_records_when()
    {
        var user = CreateUser();

        user.Block(_now);

        Assert.True(user.IsBlocked);
        Assert.Equal(_now, user.BlockedAt);
    }

    [Fact]
    public void Blocking_again_keeps_the_first_time()
    {
        var user = CreateUser();

        user.Block(_now);
        user.Block(_now.AddDays(1));

        Assert.Equal(_now, user.BlockedAt);
    }

    [Fact]
    public void Unblocking_clears_the_block()
    {
        var user = CreateUser();

        user.Block(_now);
        user.Unblock();

        Assert.False(user.IsBlocked);
        Assert.Null(user.BlockedAt);
    }

    [Fact]
    public void Unblocking_a_user_who_is_not_blocked_changes_nothing()
    {
        var user = CreateUser();

        user.Unblock();

        Assert.False(user.IsBlocked);
    }

    [Fact]
    public void Trust_can_be_granted_and_revoked_repeatedly()
    {
        var user = CreateUser();

        user.GrantTrust();
        user.GrantTrust();
        Assert.True(user.IsTrusted);

        user.RevokeTrust();
        user.RevokeTrust();
        Assert.False(user.IsTrusted);
    }

    [Fact]
    public void Blocking_leaves_trust_alone()
    {
        var user = CreateUser();
        user.GrantTrust();

        user.Block(_now);

        Assert.True(user.IsTrusted);
    }


    private static User CreateUser() => new(new UserId("user"), new DisplayName("User"), _now);
}
