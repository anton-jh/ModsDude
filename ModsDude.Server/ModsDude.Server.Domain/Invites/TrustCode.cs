using ModsDude.Server.Domain.Exceptions;
using ModsDude.Server.Domain.Users;

namespace ModsDude.Server.Domain.Invites;

/// <summary>
/// A single-use code, issued by the server's admin, that makes whoever redeems it trusted.
/// </summary>
public class TrustCode
{
    // ef
    private TrustCode() { }

    public TrustCode(InviteCode code, TrustCodeRequestId requestId, DateTimeOffset created, DateTimeOffset expiresAt)
    {
        if (expiresAt <= created)
        {
            throw new DomainValidationException("A trust code cannot expire before it is created.");
        }

        Code = code;
        RequestId = requestId;
        Created = created;
        ExpiresAt = expiresAt;
    }


    public TrustCodeId Id { get; init; } = new(Guid.NewGuid());

    public InviteCode Code { get; private set; }
    public TrustCodeRequestId RequestId { get; private set; }
    public DateTimeOffset Created { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public UserId? RedeemedBy { get; private set; }
    public DateTimeOffset? RedeemedAt { get; private set; }

    /// <summary>
    /// The redeemer's <see cref="User.TrustEpoch"/> at redemption. Unique together with
    /// <see cref="RedeemedBy"/>, so two codes redeemed by one user at once cannot both be saved, while a
    /// user whose trust was revoked can be trusted again with a new one.
    /// </summary>
    public int? RedeemedTrustEpoch { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>Counts changes. A concurrency token, so two redemptions cannot both be saved.</summary>
    public int Version { get; private set; }


    public TrustCodeStatus GetStatus(DateTimeOffset now)
    {
        if (RedeemedAt is not null)
        {
            return TrustCodeStatus.Redeemed;
        }

        if (RevokedAt is not null)
        {
            return TrustCodeStatus.Revoked;
        }

        if (ExpiresAt <= now)
        {
            return TrustCodeStatus.Expired;
        }

        return TrustCodeStatus.Active;
    }

    public void Redeem(User user, DateTimeOffset now)
    {
        if (GetStatus(now) is not TrustCodeStatus.Active)
        {
            throw new DomainValidationException($"Trust code '{Id.Value}' cannot be redeemed while {GetStatus(now)}.");
        }

        if (user.IsTrusted)
        {
            throw new DomainValidationException($"User '{user.Id.Value}' is already trusted.");
        }

        RedeemedBy = user.Id;
        RedeemedAt = now;
        RedeemedTrustEpoch = user.TrustEpoch;
        Version++;
        user.GrantTrust();
    }

    /// <summary>
    /// Gives the code back from a redeemer who is being removed: it is unredeemed again, and active
    /// again unless it has expired meanwhile. The redeemer is removed with it, so their trust is not
    /// touched here.
    /// </summary>
    public void Release()
    {
        if (RedeemedAt is null)
        {
            throw new DomainValidationException($"Trust code '{Id.Value}' has not been redeemed.");
        }

        RedeemedBy = null;
        RedeemedAt = null;
        RedeemedTrustEpoch = null;
        Version++;
    }

    /// <summary>Also brings an expired code back. A redeemed or revoked one is done with.</summary>
    public void ChangeExpiry(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (RedeemedAt is not null || RevokedAt is not null)
        {
            throw new DomainValidationException(
                $"The expiry of trust code '{Id.Value}' cannot be changed while {GetStatus(now)}.");
        }

        if (expiresAt <= now)
        {
            throw new DomainValidationException("A trust code cannot be set to expire in the past.");
        }

        ExpiresAt = expiresAt;
        Version++;
    }

    /// <summary>Idempotent. A redeemed code has already done its work and cannot be revoked.</summary>
    public void Revoke(DateTimeOffset now)
    {
        if (RedeemedAt is not null)
        {
            throw new DomainValidationException($"Trust code '{Id.Value}' has been redeemed and cannot be revoked.");
        }

        if (RevokedAt is not null)
        {
            return;
        }

        RevokedAt = now;
        Version++;
    }
}

public readonly record struct TrustCodeId(Guid Value);

/// <summary>Chosen by the admin page and repeated with a resubmit. Identifies the request, never an entity.</summary>
public readonly record struct TrustCodeRequestId(Guid Value);

public enum TrustCodeStatus
{
    Active,
    Expired,
    Redeemed,
    Revoked
}
