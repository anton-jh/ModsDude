using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Invites;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Domain.Users;
using System.Globalization;

namespace ModsDude.Server.Domain.Repos;
public class Repo : IArchivable, ITagged
{
    private readonly HashSet<RepoMembership> _memberships = [];


    // ef
    private Repo() { }

    /// <param name="firstAdmin">The signed-in user creating it, whose email is therefore confirmed.</param>
    public Repo(RepoName name, DateTimeOffset created, User firstAdmin)
    {
        Name = name;
        NameKey = NameKey.For(name.Value);
        Tag = FourDigitTag.Derive(TagSeed);
        Created = created;
        AddMember(firstAdmin, RepoMembershipLevel.Admin, isConfirmed: true);
    }


    public RepoId Id { get; private set; } = new(Guid.NewGuid());

    public RepoName Name { get; private set; }
    public NameKey NameKey { get; private set; }
    public FourDigitTag Tag { get; private set; }
    public string TagSeed => Id.Value.ToString("D", CultureInfo.InvariantCulture);
    public required AdapterData AdapterData { get; set; }
    public DateTimeOffset Created { get; }

    /// <inheritdoc cref="IArchivable.ArchivedAt"/>
    public DateTimeOffset? ArchivedAt { get; private set; }

    public bool IsArchived => ArchivedAt is not null;

    /// <summary>
    /// Counts changes to the repo itself - its name, its game settings, archiving it. A concurrency token,
    /// and what a client sends back to say which repo its change was made against.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>
    /// Counts membership changes. A concurrency token, so two requests that each passed the only-Admin
    /// check against the same memberships cannot both be saved.
    /// </summary>
    public int MembersVersion { get; private set; }


    /// <summary>Keeps the tag; the caller then checks it is free under the new name.</summary>
    public void Rename(RepoName name)
    {
        if (Name == name)
        {
            return;
        }

        Name = name;
        NameKey = NameKey.For(name.Value);
        Version++;
    }

    /// <summary>Part of a creation or a <see cref="Rename"/>, which already counts as the change.</summary>
    public void AssignTag(FourDigitTag tag)
    {
        Tag = tag;
    }

    public void Configure(AdapterConfiguration configuration)
    {
        if (AdapterData.Configuration == configuration)
        {
            return;
        }

        AdapterData = AdapterData with { Configuration = configuration };
        Version++;
    }

    /// <summary>
    /// Puts the repo away for everybody - it is repo state, not membership state, so there is no
    /// per-person version of this. Idempotent, and it does not restamp: an archive holding several
    /// repos of the same name is read by when each of them was put away.
    /// </summary>
    public void Archive(DateTimeOffset now)
    {
        if (ArchivedAt is not null)
        {
            return;
        }

        ArchivedAt = now;
        Version++;
    }

    /// <summary>
    /// Brings it back under the name it went away with. Nothing can be in the way: repo names are
    /// not unique, so an archived repo never gave its name up and never has to ask for another.
    /// </summary>
    public void Restore()
    {
        if (ArchivedAt is null)
        {
            return;
        }

        ArchivedAt = null;
        Version++;
    }


    /// <param name="isConfirmed">Whether the user's email is confirmed. Only a confirmed user can be an Admin.</param>
    public void AddMember(User user, RepoMembershipLevel level, bool isConfirmed)
    {
        AddMember(user, level, isConfirmed, invite: null);
    }

    private void AddMember(User user, RepoMembershipLevel level, bool isConfirmed, RepoInviteId? invite)
    {
        if (!Enum.IsDefined(level))
        {
            throw new DomainValidationException($"'{level}' is not a membership level.");
        }

        if (level >= RepoMembershipLevel.Admin && !isConfirmed)
        {
            throw new DomainValidationException($"User '{user.Id.Value}' has not confirmed their email and cannot be an Admin.");
        }

        if (user.IsBlocked)
        {
            throw new DomainValidationException($"Cannot add blocked user '{user.Id.Value}' to repo '{Id.Value}'.");
        }

        if (HasMember(user.Id))
        {
            throw new DomainValidationException($"User '{user.Id.Value}' is already a member of repo '{Id.Value}'.");
        }

        _memberships.Add(new RepoMembership(user.Id, Id, level) { User = user, InviteId = invite });
        MembersVersion++;
    }

    /// <summary>The invite's status, judged against its inviter's current level in this repo.</summary>
    public InviteStatus GetInviteStatus(RepoInvite invite, DateTimeOffset now)
    {
        if (invite.RepoId != Id)
        {
            throw new DomainValidationException($"Invite '{invite.Id.Value}' belongs to another repo than '{Id.Value}'.");
        }

        return invite.GetStatus(now, InviterLevelOf(invite));
    }

    /// <summary>
    /// Adds the user at the invite's level, records the invite on the membership and charges it one
    /// use. An invite never grants Admin, so the user's confirmation does not matter here.
    /// </summary>
    public void Join(User user, RepoInvite invite, DateTimeOffset now)
    {
        if (GetInviteStatus(invite, now) is var status and not InviteStatus.Active)
        {
            throw new DomainValidationException($"Invite '{invite.Id.Value}' cannot be redeemed while {status}.");
        }

        var inviterLevel = InviterLevelOf(invite);

        AddMember(user, invite.GrantedLevel, isConfirmed: false, invite.Id);
        invite.Redeem(now, inviterLevel);
    }

    /// <summary>
    /// Takes back a <see cref="Join"/>: removes the membership and gives the invite its use back.
    /// For a sign-up whose email was never confirmed.
    /// </summary>
    /// <param name="invite">The invite recorded on the membership, or null where none is.</param>
    public void UndoJoin(UserId userId, RepoInvite? invite)
    {
        var membership = GetMembership(userId)
            ?? throw new DomainValidationException($"User '{userId.Value}' is not a member of repo '{Id.Value}'.");

        if (membership.InviteId != invite?.Id)
        {
            throw new DomainValidationException($"Membership of user '{userId.Value}' in repo '{Id.Value}' was not made with invite '{invite?.Id.Value}'.");
        }

        if (IsOnlyAdmin(userId))
        {
            throw new DomainValidationException($"Cannot remove the only Admin of repo '{Id.Value}'.");
        }

        _memberships.Remove(membership);
        MembersVersion++;
        invite?.Release();
    }

    /// <summary>
    /// Demoting the only Admin is refused for the same reason kicking them is: it leaves a repo
    /// nobody can administer, and no remaining member can undo it. Setting the level a member already
    /// has changes nothing, so a repeated request does not count as a change.
    /// </summary>
    /// <param name="isConfirmed">Whether the member's email is confirmed. Only a confirmed user can be an Admin.</param>
    public void UpdateMembershipLevel(UserId userId, RepoMembershipLevel level, bool isConfirmed)
    {
        if (!Enum.IsDefined(level))
        {
            throw new DomainValidationException($"'{level}' is not a membership level.");
        }

        if (level >= RepoMembershipLevel.Admin && !isConfirmed)
        {
            throw new DomainValidationException($"User '{userId.Value}' has not confirmed their email and cannot be an Admin.");
        }

        var membership = GetMembership(userId)
            ?? throw new DomainValidationException($"User '{userId.Value}' is not a member of repo '{Id.Value}'.");

        if (membership.Level == level)
        {
            return;
        }

        if (level < RepoMembershipLevel.Admin && IsOnlyAdmin(userId))
        {
            throw new DomainValidationException($"Cannot demote the only Admin of repo '{Id.Value}'.");
        }

        membership.Level = level;
        MembersVersion++;
    }

    public void KickMember(UserId userId)
    {
        var membership = GetMembership(userId)
            ?? throw new DomainValidationException($"User '{userId.Value}' is not a member of repo '{Id.Value}'.");

        if (IsOnlyAdmin(userId))
        {
            throw new DomainValidationException($"Cannot kick the only Admin of repo '{Id.Value}'.");
        }

        _memberships.Remove(membership);
        MembersVersion++;
    }

    public bool HasMember(UserId userId)
    {
        return _memberships.Any(x => x.UserId == userId);
    }

    public RepoMembership? GetMembership(UserId userId)
    {
        return _memberships.FirstOrDefault(x => x.UserId == userId);
    }


    private RepoMembershipLevel? InviterLevelOf(RepoInvite invite)
    {
        return invite.CreatedBy is UserId inviter ? GetMembership(inviter)?.Level : null;
    }

    private User UserOf(RepoMembership membership)
    {
        return membership.User
            ?? throw new InvalidOperationException($"Membership of user '{membership.UserId.Value}' in repo '{Id.Value}' was loaded without its user.");
    }

    /// <summary>
    /// Whether <paramref name="userId"/> is an admin and no other admin who is not blocked remains: a
    /// blocked admin cannot administer anything, so a repo left with only those is left with nobody.
    /// </summary>
    public bool IsOnlyAdmin(UserId userId)
    {
        var membership = _memberships.FirstOrDefault(x => x.UserId == userId);

        if (membership?.Level != RepoMembershipLevel.Admin)
        {
            return false;
        }

        return !_memberships.Any(x => x.UserId != userId && x.Level == RepoMembershipLevel.Admin && !UserOf(x).IsBlocked);
    }
}

public readonly record struct RepoId(Guid Value);

/// <summary>
/// What a repo is called. Nothing makes it unique and nothing here tries to: two groups who both
/// called theirs Vanilla both have a Vanilla, and a list showing both of them disambiguates at the
/// point of display with <see cref="Repo.Tag"/> rather than by making somebody rename theirs. See
/// <see cref="NameRule"/>.
/// </summary>
public readonly record struct RepoName
{
    public RepoName(string value)
    {
        Value = NameRule.Validated(value, "repo");
    }


    public string Value { get; }

    public override string ToString() => Value;
}

public record AdapterData(AdapterIdentifier Id, AdapterConfiguration Configuration);
public readonly record struct AdapterIdentifier(string Value);
public readonly record struct AdapterConfiguration(string Value);
