namespace Drive.Contracts.Auth;

/// <summary>
/// Signs a user in. Without a <see cref="DeviceId"/> the tokens are user-scoped: they may register a
/// device and call account routes, but not take leases or upload. With the id of a device already
/// registered to this user, the tokens carry that device.
/// </summary>
public sealed record LoginRequest(string Email, string Password, DeviceId? DeviceId = null);

/// <summary>
/// A token pair. The access token is a signed JWT valid for <see cref="ExpiresInSeconds"/> and carries
/// the user and, once a device is bound, the device. Refresh tokens rotate: each refresh invalidates
/// the one presented and returns a new one.
/// </summary>
public sealed record TokenResponse(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresAt,
    int ExpiresInSeconds,
    UserId UserId,
    DeviceId? DeviceId);

public sealed record RefreshRequest(string RefreshToken);

/// <summary>Revokes the refresh token and the family it was rotated from. Safe to repeat.</summary>
public sealed record LogoutRequest(string RefreshToken);

public sealed record WhoAmIResponse(UserId UserId, string Email, bool IsAdmin, DeviceId? DeviceId);

/// <summary>Admin only. Sign-up is closed, so this is the only way to add a user after the first admin.</summary>
public sealed record CreateUserRequest(string Email, string Password, bool IsAdmin = false);

public sealed record UserInfo(UserId Id, string Email, bool IsAdmin, DateTimeOffset CreatedAt);

/// <summary>
/// Registers the calling machine. <see cref="DeviceId"/> is minted by the client and stored with its
/// local state, so repeating the request with the same id and user returns the same device.
/// </summary>
public sealed record RegisterDeviceRequest(DeviceId DeviceId, string Name, string Platform);

public sealed record DeviceInfo(DeviceId Id, string Name, string Platform, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt);

/// <summary>The registered device and a token pair bound to it, replacing the user-scoped pair used to register.</summary>
public sealed record RegisterDeviceResponse(DeviceInfo Device, TokenResponse Tokens);

public sealed record DeviceList(IReadOnlyList<DeviceInfo> Items);
