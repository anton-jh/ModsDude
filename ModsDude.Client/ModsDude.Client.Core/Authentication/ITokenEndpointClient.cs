namespace ModsDude.Client.Core.Authentication;

public interface ITokenEndpointClient
{
    /// <exception cref="TokenGrantRejectedException">The code was refused.</exception>
    Task<TokenSet> ExchangeCodeAsync(string code, string codeVerifier, Uri redirectUri, CancellationToken cancellationToken);

    /// <summary>The refresh token handed in is used up; the returned set carries the one that replaces it.</summary>
    /// <exception cref="TokenGrantRejectedException">The refresh token was refused.</exception>
    Task<TokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken);

    /// <summary>The refresh token can no longer be used. A token the server does not know counts as revoked.</summary>
    /// <exception cref="HttpRequestException">The server could not be reached or did not take the request.</exception>
    Task RevokeAsync(string refreshToken, CancellationToken cancellationToken);
}
