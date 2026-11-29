using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Invites;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Domain.Tests.Repos;

public class RepoMembershipTests
{
    private static readonly DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly User _creator = new(new UserId("creator"), new DisplayName("Creator"), _now);
    private readonly User _other = new(new UserId("other"), new DisplayName("Other"), _now);


    [Fact]
    public void The_creator_becomes_an_admin()
    {
        var repo = CreateRepo();

        Assert.Equal(RepoMembershipLevel.Admin, repo.GetMembership(_creator.Id)?.Level);
    }

    [Fact]
    public void A_blocked_user_cannot_create_a_repo()
    {
        _creator.Block(_now);

        Assert.Throws<DomainValidationException>(CreateRepo);
    }

    [Fact]
    public void Adding_a_member_gives_them_the_level_they_were_added_at()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Guest, isConfirmed: true);

        Assert.Equal(RepoMembershipLevel.Guest, repo.GetMembership(_other.Id)?.Level);
    }

    [Fact]
    public void Adding_a_user_who_is_already_a_member_is_refused_and_leaves_their_level_alone()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Guest, isConfirmed: true);

        Assert.Throws<DomainValidationException>(() => repo.AddMember(_other, RepoMembershipLevel.Admin, isConfirmed: true));
        Assert.Equal(RepoMembershipLevel.Guest, repo.GetMembership(_other.Id)?.Level);
    }

    [Fact]
    public void Adding_a_blocked_user_is_refused()
    {
        var repo = CreateRepo();

        _other.Block(_now);

        Assert.Throws<DomainValidationException>(() => repo.AddMember(_other, RepoMembershipLevel.Member, isConfirmed: true));
        Assert.False(repo.HasMember(_other.Id));
    }

    [Fact]
    public void Updating_the_level_of_a_user_who_is_not_a_member_is_refused()
    {
        var repo = CreateRepo();

        Assert.Throws<DomainValidationException>(() => repo.UpdateMembershipLevel(_other.Id, RepoMembershipLevel.Member, isConfirmed: true));
        Assert.False(repo.HasMember(_other.Id));
    }

    [Fact]
    public void Updating_the_level_of_an_existing_member_replaces_it()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Guest, isConfirmed: true);
        repo.UpdateMembershipLevel(_other.Id, RepoMembershipLevel.Admin, isConfirmed: true);

        Assert.Equal(RepoMembershipLevel.Admin, repo.GetMembership(_other.Id)?.Level);
    }

    [Fact]
    public void Kicking_a_member_removes_them()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Member, isConfirmed: true);
        repo.KickMember(_other.Id);

        Assert.False(repo.HasMember(_other.Id));
    }

    [Fact]
    public void Kicking_a_user_who_is_not_a_member_is_refused()
    {
        var repo = CreateRepo();

        Assert.Throws<DomainValidationException>(() => repo.KickMember(_other.Id));
    }

    [Fact]
    public void Kicking_the_only_admin_is_refused()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Member, isConfirmed: true);

        Assert.Throws<DomainValidationException>(() => repo.KickMember(_creator.Id));
        Assert.True(repo.HasMember(_creator.Id));
    }

    [Fact]
    public void Kicking_an_admin_is_allowed_once_another_admin_exists()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Admin, isConfirmed: true);
        repo.KickMember(_creator.Id);

        Assert.False(repo.HasMember(_creator.Id));
    }

    [Fact]
    public void Demoting_the_only_admin_is_refused()
    {
        var repo = CreateRepo();

        Assert.Throws<DomainValidationException>(() => repo.UpdateMembershipLevel(_creator.Id, RepoMembershipLevel.Guest, isConfirmed: true));
        Assert.Equal(RepoMembershipLevel.Admin, repo.GetMembership(_creator.Id)?.Level);
    }

    [Fact]
    public void Demoting_an_admin_is_allowed_once_another_admin_exists()
    {
        var repo = CreateRepo();

        repo.AddMember(_other, RepoMembershipLevel.Admin, isConfirmed: true);
        repo.UpdateMembershipLevel(_creator.Id, RepoMembershipLevel.Member, isConfirmed: true);

        Assert.Equal(RepoMembershipLevel.Member, repo.GetMembership(_creator.Id)?.Level);
    }

    [Fact]
    public void Promoting_the_only_admin_to_admin_again_is_not_a_demotion()
    {
        var repo = CreateRepo();

        repo.UpdateMembershipLevel(_creator.Id, RepoMembershipLevel.Admin, isConfirmed: true);

        Assert.Equal(RepoMembershipLevel.Admin, repo.GetMembership(_creator.Id)?.Level);
    }

    [Fact]
    public void A_user_who_was_never_added_has_no_membership()
    {
        var repo = CreateRepo();

        Assert.False(repo.HasMember(_other.Id));
        Assert.Null(repo.GetMembership(_other.Id));
    }

    [Fact]
    public void Every_membership_change_moves_the_revision_on()
    {
        var repo = CreateRepo();
        var revisions = new List<int> { repo.MembersVersion };

        repo.AddMember(_other, RepoMembershipLevel.Guest, isConfirmed: true);
        revisions.Add(repo.MembersVersion);

        repo.UpdateMembershipLevel(_other.Id, RepoMembershipLevel.Member, isConfirmed: true);
        revisions.Add(repo.MembersVersion);

        repo.KickMember(_other.Id);
        revisions.Add(repo.MembersVersion);

        Assert.Equal(revisions.Distinct().Count(), revisions.Count);
    }

    [Fact]
    public void Setting_the_level_a_member_already_has_leaves_the_revision_alone()
    {
        var repo = CreateRepo();
        repo.AddMember(_other, RepoMembershipLevel.Member, isConfirmed: true);
        var before = repo.MembersVersion;

        repo.UpdateMembershipLevel(_other.Id, RepoMembershipLevel.Member, isConfirmed: true);

        Assert.Equal(before, repo.MembersVersion);
    }

    [Fact]
    public void A_refused_change_leaves_the_revision_alone()
    {
        var repo = CreateRepo();
        var before = repo.MembersVersion;

        Assert.Throws<DomainValidationException>(() => repo.KickMember(_creator.Id));
        Assert.Throws<DomainValidationException>(() => repo.UpdateMembershipLevel(_creator.Id, RepoMembershipLevel.Member, isConfirmed: true));

        Assert.Equal(before, repo.MembersVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    public void A_level_that_is_not_defined_is_refused(int level)
    {
        var repo = CreateRepo();
        repo.AddMember(_other, RepoMembershipLevel.Guest, isConfirmed: true);

        Assert.Throws<DomainValidationException>(() => repo.AddMember(new User(new UserId("third"), new DisplayName("Third"), _now), (RepoMembershipLevel)level, isConfirmed: true));
        Assert.Throws<DomainValidationException>(() => repo.UpdateMembershipLevel(_other.Id, (RepoMembershipLevel)level, isConfirmed: true));
        Assert.Equal(RepoMembershipLevel.Guest, repo.GetMembership(_other.Id)?.Level);
    }

    [Fact]
    public void An_admin_beside_only_blocked_admins_is_the_only_admin()
    {
        var repo = CreateRepo();
        repo.AddMember(_other, RepoMembershipLevel.Admin, isConfirmed: true);

        _other.Block(_now);

        Assert.True(repo.IsOnlyAdmin(_creator.Id));
        Assert.Throws<DomainValidationException>(() => repo.UpdateMembershipLevel(_creator.Id, RepoMembershipLevel.Member, isConfirmed: true));
        Assert.Throws<DomainValidationException>(() => repo.KickMember(_creator.Id));
    }

    [Fact]
    public void A_blocked_admin_can_be_removed_while_an_unblocked_one_remains()
    {
        var repo = CreateRepo();
        repo.AddMember(_other, RepoMembershipLevel.Admin, isConfirmed: true);

        _other.Block(_now);
        repo.KickMember(_other.Id);

        Assert.False(repo.HasMember(_other.Id));
    }


    [Fact]
    public void An_unconfirmed_user_cannot_be_promoted_to_admin()
    {
        var repo = CreateRepo();
        repo.AddMember(_other, RepoMembershipLevel.Member, isConfirmed: false);

        Assert.Throws<DomainValidationException>(() => repo.UpdateMembershipLevel(_other.Id, RepoMembershipLevel.Admin, isConfirmed: false));
        Assert.Equal(RepoMembershipLevel.Member, repo.GetMembership(_other.Id)?.Level);
    }

    [Fact]
    public void An_unconfirmed_user_cannot_be_added_as_admin()
    {
        var repo = CreateRepo();

        Assert.Throws<DomainValidationException>(() => repo.AddMember(_other, RepoMembershipLevel.Admin, isConfirmed: false));
        Assert.False(repo.HasMember(_other.Id));
    }

    [Fact]
    public void Joining_records_the_invite_on_the_membership()
    {
        var repo = CreateRepo();
        var invite = CreateInvite(repo);

        repo.Join(_other, invite, _now);

        Assert.Equal(invite.Id, repo.GetMembership(_other.Id)?.InviteId);
        Assert.Null(repo.GetMembership(_creator.Id)?.InviteId);
    }

    [Fact]
    public void Undoing_a_join_removes_the_member_and_gives_the_use_back()
    {
        var repo = CreateRepo();
        var invite = CreateInvite(repo, maximumUses: 1);
        repo.Join(_other, invite, _now);
        var membersVersion = repo.MembersVersion;

        repo.UndoJoin(_other.Id, invite);

        Assert.False(repo.HasMember(_other.Id));
        Assert.Equal(0, invite.Uses);
        Assert.Equal(InviteStatus.Active, repo.GetInviteStatus(invite, _now));
        Assert.Equal(membersVersion + 1, repo.MembersVersion);
    }

    [Fact]
    public void Undoing_a_join_with_another_invite_is_refused()
    {
        var repo = CreateRepo();
        var invite = CreateInvite(repo);
        repo.Join(_other, invite, _now);

        Assert.Throws<DomainValidationException>(() => repo.UndoJoin(_other.Id, CreateInvite(repo)));
        Assert.Throws<DomainValidationException>(() => repo.UndoJoin(_other.Id, null));
        Assert.True(repo.HasMember(_other.Id));
    }

    [Fact]
    public void Undoing_the_join_of_the_only_admin_is_refused()
    {
        var repo = CreateRepo();
        repo.Join(_other, CreateInvite(repo), _now);
        repo.UpdateMembershipLevel(_other.Id, RepoMembershipLevel.Admin, isConfirmed: true);
        repo.UpdateMembershipLevel(_creator.Id, RepoMembershipLevel.Member, isConfirmed: true);

        Assert.Throws<DomainValidationException>(() => repo.UndoJoin(_other.Id, null));
        Assert.True(repo.HasMember(_other.Id));
    }


    private RepoInvite CreateInvite(Repo repo, int? maximumUses = null)
        => new(repo.Id, InviteCodes.Generate(), new RepoInviteRequestId(Guid.NewGuid()), RepoMembershipLevel.Member, _creator.Id, _now, _now.AddDays(7), maximumUses);

    private Repo CreateRepo() => new(new RepoName("repo"), _now, _creator)
    {
        AdapterData = new AdapterData(new AdapterIdentifier("_test@1"), new AdapterConfiguration("{}"))
    };
}
