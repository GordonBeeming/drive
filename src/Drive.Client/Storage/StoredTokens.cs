namespace Drive.Client.Storage;

/// <summary>The token pair a signed-in device keeps between runs.</summary>
public sealed record StoredTokens(string AccessToken, string RefreshToken, DateTimeOffset AccessTokenExpiresAt)
{
    /// <summary>The generated record text would print both tokens, so a stray log line or exception can never leak them.</summary>
    public override string ToString() => "StoredTokens { redacted }";
}
