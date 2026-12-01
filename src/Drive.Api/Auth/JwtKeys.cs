using System.Security.Cryptography;
using System.Text;
using Drive.Api.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Drive.Api.Auth;

/// <summary>
/// The access-token signing key and, during a rotation, the one before it. New tokens are signed with
/// the current key; both are accepted, so a rotation is a configuration change followed, one token
/// lifetime later, by dropping the previous key.
/// </summary>
public sealed class JwtKeys
{
    public JwtKeys(IOptions<DriveOptions> options)
    {
        var auth = options.Value.Auth;
        Current = Build(auth.SigningKey, "Drive:Auth:SigningKey")
            ?? throw new InvalidOperationException("Drive:Auth:SigningKey is not configured.");
        Previous = Build(auth.PreviousSigningKey, "Drive:Auth:PreviousSigningKey");
    }

    public SymmetricSecurityKey Current { get; }

    public SymmetricSecurityKey? Previous { get; }

    public IReadOnlyList<SecurityKey> ValidationKeys => Previous is null ? [Current] : [Current, Previous];

    private static SymmetricSecurityKey? Build(string? configured, string name)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var bytes = TryBase64(configured) ?? Encoding.UTF8.GetBytes(configured);
        if (bytes.Length < AuthOptions.MinimumKeyBytes)
        {
            throw new InvalidOperationException($"{name} must be at least {AuthOptions.MinimumKeyBytes} bytes.");
        }

        return new SymmetricSecurityKey(bytes)
        {
            KeyId = Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 8)),
        };
    }

    private static byte[]? TryBase64(string text)
    {
        var buffer = new byte[text.Length];
        return Convert.TryFromBase64String(text, buffer, out var written) && written >= AuthOptions.MinimumKeyBytes
            ? buffer[..written]
            : null;
    }
}
