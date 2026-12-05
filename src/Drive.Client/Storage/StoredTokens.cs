namespace Drive.Client.Storage;

/// <summary>The token pair a signed-in device keeps between runs.</summary>
/// <param name="AccessToken">The short-lived bearer token.</param>
/// <param name="RefreshToken">The token that obtains the next pair.</param>
/// <param name="AccessTokenExpiresAt">When the access token lapses.</param>
/// <param name="ApiUrl">
/// The API these tokens were issued by (scheme, host and port). The client sends them nowhere else, so a configuration that
/// came to point at another deployment cannot make them travel there. Null only when a stored session has no address (it
/// predates the binding); such tokens are never sent, and the person signs in again. Every place that creates tokens states
/// the address, so there is no default.
/// </param>
public sealed record StoredTokens(string AccessToken, string RefreshToken, DateTimeOffset AccessTokenExpiresAt, string? ApiUrl)
{
    /// <summary>The generated record text would print both tokens, so a stray log line or exception can never leak them.</summary>
    public override string ToString() => "StoredTokens { redacted }";
}
