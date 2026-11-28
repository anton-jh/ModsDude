using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ModsDude.Server.Domain.Storage;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Changes;

namespace ModsDude.Server.Persistence.EntityTypeConfigurations;
internal class UserEntityTypeConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id);

        // Not unique: two people called Anton keep the name each of them chose, and a list showing
        // both of them says which is which with their tag.
        builder.Property(x => x.DisplayName);

        builder.Property(x => x.Tag).HasMaxLength(4);
        builder.HasIndex(x => new { x.NameKey, x.Tag }).IsUnique().HasDatabaseName(UserConstraints.TagIndex);

        builder.Property(x => x.AvatarHash).HasMaxLength(Sha256Hex.Length);

        // Counted by the database - see UserChanges.
        builder.Property<long>(UserChanges.CounterColumn).ValueGeneratedOnAddOrUpdate().HasDefaultValue(0L);

        builder.HasMany(x => x.RepoMemberships).WithOne(x => x.User).HasForeignKey(x => x.UserId);
        builder.Navigation(x => x.RepoMemberships).AutoInclude();
    }
}

public static class UserConstraints
{
    /// <summary>Violated by a second user with the same tag under the same name key.</summary>
    public const string TagIndex = "IX_Users_NameKey_Tag";
}
