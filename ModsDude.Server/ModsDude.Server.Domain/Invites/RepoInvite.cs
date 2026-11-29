using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Domain.Invites;

/// <summary>
/// A code that lets whoever holds it join one repo at one level.
/// </summary>
/// <remarks>
/// Joining is an act by the person joining, which is the whole point: nobody can be put into a repo
/// by a stranger who guessed their name, and a user is reachable only by people they gave a code to.
/// The limits are the counterweight - a code shared once travels further than it was meant to, so it
/// always expires, can also be capped by uses, and can be revoked when it has served its purpose.
/// </remarks>
/// <remarks>
/// <b>An invite can never grant Admin.</b> A code is a secret that travels, and the whole point of
/// the limits above is the admission that one can end up somewhere it was not meant to go. Everything
/// a leaked Guest or Member code costs is recoverable by an admin - kick the stranger, revoke the
/// code. A leaked Admin code hands over the power to do that, which nothing can take back. Admin is
/// therefore only ever granted deliberately, to a named person who is already in the repo.
/// </remarks>
/// <remarks>
/// <b>An invite works only while its inviter could still make it</b>: still in the repo, at Member or
/// above, and at least at the level it grants. Kicking, leaving and demoting therefore stop the
/// inviter's codes without touching them, and regaining the access starts them again. One made by an
/// operator on the admin pages has no inviter to lose.
/// </remarks>
public class RepoInvite
{
    // ef
    private RepoInvite() { }

    public RepoInvite(
        RepoId repoId,
        InviteCode code,
        RepoInviteRequestId requestId,
        RepoMembershipLevel grantedLevel,
        UserId? createdBy,
        DateTimeOffset created,
        DateTimeOffset expiresAt,
        int? maximumUses)
    {
        if (!Enum.IsDefined(grantedLevel))
        {
            throw new DomainValidationException($"'{grantedLevel}' is not a membership level.");
        }

        if (grantedLevel >= RepoMembershipLevel.Admin)
        {
            throw new DomainValidationException("An invite cannot grant Admin.");
        }

        if (maximumUses is <= 0)
        {
            throw new DomainValidationException($"An invite cannot be limited to {maximumUses} uses.");
        }

        if (expiresAt <= created)
        {
            throw new DomainValidationException("An invite cannot expire before it is created.");
        }

        RepoId = repoId;
        Code = code;
        RequestId = requestId;
        GrantedLevel = grantedLevel;
        CreatedBy = createdBy;
        Created = created;
        ExpiresAt = expiresAt;
        MaximumUses = maximumUses;
    }


    public RepoInviteId Id { get; init; } = new(Guid.NewGuid());

    public RepoId RepoId { get; private set; }
    public InviteCode Code { get; private set; }
    public RepoInviteRequestId RequestId { get; private set; }
    public RepoMembershipLevel GrantedLevel { get; private set; }
    /// <summary>Null where an operator created it on the admin pages.</summary>
    public UserId? CreatedBy { get; private set; }
    public DateTimeOffset Created { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>Null where the invite was created without a use limit.</summary>
    public int? MaximumUses { get; private set; }

    /// <summary>Successful joins. A redemption that failed - already a member, revoked - is not one.</summary>
    public int Uses { get; private set; }

    public bool IsRevoked { get; private set; }

    /// <summary>Counts changes. A concurrency token, so two redemptions of its last use cannot both be saved.</summary>
    public int Version { get; private set; }

    /// <summary>
    /// When somebody took this off the repo's invite list, or null while it is still on it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not the same fact as revocation, and not the same fact as being dead.</b> A revoked invite
    /// is dismissed by the same gesture, because "stop this code working" and "take it off my list"
    /// are one act. An <see cref="InviteStatus.Expired"/> or <see cref="InviteStatus.Exhausted"/> one
    /// stays on the list until somebody says otherwise: it is the only evidence that the invite was
    /// made at all, and its absence would read as "I forgot to create one" rather than "it ran out".
    /// </para>
    /// <para>
    /// <b>The row survives.</b> Dismissal hides an invite; it does not delete the record of who came
    /// in through which code, and it does not free the code for reuse - a dismissed invite is still
    /// refused by <see cref="Redeem"/> for whatever reason it was already refused.
    /// </para>
    /// <para>
    /// Repo-level, like every other fact here. Any Member may revoke any invite, so any Member may
    /// dismiss one, and the list is the same list for everybody.
    /// </para>
    /// </remarks>
    public DateTimeOffset? DismissedAt { get; private set; }


    /// <param name="inviterLevel">
    /// The level <see cref="CreatedBy"/> holds in the repo now, or null where they are not in it.
    /// Unused for an invite an operator made.
    /// </param>
    /// <remarks>
    /// The invite's own limits are reported ahead of its inviter's access: they are final, and the
    /// access can come back.
    /// </remarks>
    public InviteStatus GetStatus(DateTimeOffset now, RepoMembershipLevel? inviterLevel)
    {
        var own = GetOwnStatus(now);

        return own is InviteStatus.Active && IsBackedBy(inviterLevel) is false
            ? InviteStatus.InviterLostAccess
            : own;
    }

    /// <summary>
    /// The status by the invite's own limits alone, whatever its inviter's access. Revocation is
    /// reported ahead of the other two because it is the one somebody chose, and the one they will
    /// look for after choosing it.
    /// </summary>
    public InviteStatus GetOwnStatus(DateTimeOffset now)
    {
        if (IsRevoked)
        {
            return InviteStatus.Revoked;
        }

        if (ExpiresAt <= now)
        {
            return InviteStatus.Expired;
        }

        if (MaximumUses is int maximum && Uses >= maximum)
        {
            return InviteStatus.Exhausted;
        }

        return InviteStatus.Active;
    }

    /// <param name="inviterLevel">See <see cref="GetStatus"/>.</param>
    public void Redeem(DateTimeOffset now, RepoMembershipLevel? inviterLevel)
    {
        if (GetStatus(now, inviterLevel) is var status and not InviteStatus.Active)
        {
            throw new InvalidOperationException($"Invite '{Id.Value}' cannot be redeemed while {status}.");
        }

        Uses++;
        Version++;
    }

    /// <summary>
    /// Gives back a use whose join was undone. Changes nothing else, so an expired or revoked invite
    /// stays that way.
    /// </summary>
    public void Release()
    {
        if (Uses <= 0)
        {
            throw new DomainValidationException($"Invite '{Id.Value}' has no use to give back.");
        }

        Uses--;
        Version++;
    }

    /// <summary>
    /// Irreversible on purpose. An invite is a secret that has been out in the world, and one that
    /// could be switched back on would be a secret nobody could ever finish retiring. Takes it off
    /// the list at the same time - see <see cref="DismissedAt"/>.
    /// </summary>
    public void Revoke(DateTimeOffset now)
    {
        IsRevoked = true;

        // Revoking is one gesture, not two. Somebody switching a code off is done with it, and
        // leaving it on the list afterwards means every retired code accumulates there forever.
        DismissedAt = now;
        Version++;
    }

    /// <summary>
    /// Takes a dead invite off the list.
    /// </summary>
    /// <remarks>
    /// <b>Refuses one that is active by its own limits.</b> Hiding a code that still works would leave
    /// it live, in the world, and off the only screen from which it could be revoked. One stopped only
    /// by its inviter's access counts as working, because that access can come back. That is the one
    /// state this must never be able to produce, which is why it is checked here and not only at the
    /// endpoint.
    /// </remarks>
    public void Dismiss(DateTimeOffset now)
    {
        if (GetOwnStatus(now) is InviteStatus.Active)
        {
            throw new DomainValidationException(
                $"Invite '{Id.Value}' still works, so it can be revoked but not dismissed.");
        }

        DismissedAt = now;
        Version++;
    }


    private bool IsBackedBy(RepoMembershipLevel? inviterLevel)
        => CreatedBy is null
        || (inviterLevel is RepoMembershipLevel level && level >= RepoMembershipLevel.Member && level >= GrantedLevel);
}

public readonly record struct RepoInviteId(Guid Value);

public readonly record struct RepoInviteRequestId(Guid Value);

public enum InviteStatus
{
    Active,
    Expired,
    Exhausted,
    Revoked,

    /// <summary>Its inviter left the repo, or no longer holds the access the invite grants.</summary>
    InviterLostAccess
}
