using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Domain.Users;
using System.Globalization;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// Tags no two test entities share, for helpers that create many users of one name: a derived tag
/// would collide under the unique index now and then.
/// </summary>
public static class TestTags
{
    private static int _next;


    public static FourDigitTag Next()
    {
        return new((Interlocked.Increment(ref _next) % 10000).ToString("D4", CultureInfo.InvariantCulture));
    }

    public static User WithTestTag(User user)
    {
        user.AssignTag(Next());

        return user;
    }
}
