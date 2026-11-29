using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Accounts;

namespace ModsDude.Server.Persistence.Extensions.EntityExtensions;

public static class UserAccountExtensions
{
    /// <summary>Whether the user has an account whose email is confirmed.</summary>
    public static Task<bool> IsConfirmedAsync(this DbSet<UserAccount> dbSet, UserId userId, CancellationToken cancellationToken)
    {
        return dbSet.AnyAsync(x => x.Id == userId.Value && x.EmailConfirmed, cancellationToken);
    }
}
