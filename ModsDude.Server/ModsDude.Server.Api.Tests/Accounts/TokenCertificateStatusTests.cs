using ModsDude.Server.Api.Accounts;

namespace ModsDude.Server.Api.Tests.Accounts;

public class TokenCertificateStatusTests
{
    private static readonly DateTimeOffset _now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);


    [Fact]
    public void A_certificate_further_off_than_the_warning_period_is_not_expiring()
    {
        var status = new TokenCertificateStatus([new("Signing", _now + TokenCertificateStatus.WarningPeriod + TimeSpan.FromSeconds(1))]);

        Assert.Empty(status.ExpiringBy(_now));
    }

    [Fact]
    public void A_certificate_at_the_start_of_the_warning_period_is_expiring()
    {
        var status = new TokenCertificateStatus([new("Signing", _now + TokenCertificateStatus.WarningPeriod)]);

        Assert.Equal(["Signing"], status.ExpiringBy(_now).Select(x => x.Name));
    }

    [Fact]
    public void An_expired_certificate_is_expiring_and_expired()
    {
        var expired = new TokenCertificateExpiry("Signing", _now.AddDays(-1));

        Assert.Equal([expired], new TokenCertificateStatus([expired]).ExpiringBy(_now));
        Assert.True(expired.IsExpiredAt(_now));
    }

    [Fact]
    public void A_certificate_still_valid_is_not_expired()
    {
        Assert.False(new TokenCertificateExpiry("Signing", _now.AddDays(1)).IsExpiredAt(_now));
    }

    [Fact]
    public void Expiring_certificates_come_soonest_first_then_by_name()
    {
        var status = new TokenCertificateStatus(
        [
            new("Signing", _now.AddDays(30)),
            new("Encryption", _now.AddDays(10)),
            new("B", _now.AddDays(20)),
            new("A", _now.AddDays(20))
        ]);

        Assert.Equal(["Encryption", "A", "B", "Signing"], status.ExpiringBy(_now).Select(x => x.Name));
    }

    [Fact]
    public void No_certificates_expire()
    {
        Assert.Empty(TokenCertificateStatus.None.ExpiringBy(_now));
    }
}
