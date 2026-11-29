using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ModsDude.Server.Domain.Invites;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Persistence.ValueConverters;

namespace ModsDude.Server.Persistence.EntityTypeConfigurations;
internal class RepoInviteEntityTypeConfiguration : IEntityTypeConfiguration<RepoInvite>
{
    public void Configure(EntityTypeBuilder<RepoInvite> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Code);
        builder.HasIndex(x => x.Code).IsUnique();

        // Per repo, so a request ID sent to another repo cannot return that repo's invite.
        builder.HasIndex(x => new { x.RepoId, x.RequestId }).IsUnique();

        builder.Property(x => x.GrantedLevel)
            .HasConversion<RepoMembershipLevelValueConverter>();

        builder.ToTable(x =>
        {
            x.HasCheckConstraint("CK_RepoInvites_GrantedLevel", RepoMembershipLevelValueConverter.CheckConstraintSql("GrantedLevel"));
            x.HasCheckConstraint("CK_RepoInvites_ExpiresAfterCreated", "\"ExpiresAt\" > \"Created\"");
            x.HasCheckConstraint("CK_RepoInvites_UsesNotNegative", "\"Uses\" >= 0");
        });

        // Two people redeeming the last use of a capped invite at the same moment would otherwise
        // both read Uses, both write Uses + 1, and both get in. The second write loses instead.
        builder.Property(x => x.Version).IsConcurrencyToken();

        builder.HasOne<Repo>().WithMany().HasForeignKey(x => x.RepoId).OnDelete(DeleteBehavior.Cascade);
    }
}
