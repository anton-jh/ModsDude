namespace ModsDude.Server.Api.Accounts;

/// <summary>When the token certificates in use run out. Empty where none are loaded: in Development, and while describing the API.</summary>
public sealed record TokenCertificateStatus(IReadOnlyList<TokenCertificateExpiry> Certificates)
{
    /// <summary>How long before a certificate runs out that it is warned about.</summary>
    public static readonly TimeSpan WarningPeriod = TimeSpan.FromDays(60);

    public static TokenCertificateStatus None { get; } = new([]);


    /// <summary>Soonest first.</summary>
    public IReadOnlyList<TokenCertificateExpiry> ExpiringBy(DateTimeOffset now)
    {
        return Certificates
            .Where(x => x.NotAfter - now <= WarningPeriod)
            .OrderBy(x => x.NotAfter)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToList();
    }
}

/// <param name="NotAfter">UTC.</param>
public sealed record TokenCertificateExpiry(string Name, DateTimeOffset NotAfter)
{
    public bool IsExpiredAt(DateTimeOffset now) => NotAfter <= now;
}
