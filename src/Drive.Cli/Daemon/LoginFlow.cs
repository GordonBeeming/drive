using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;

namespace Drive.Cli;

/// <summary>Signing in and registering this machine, shared by <c>drive login</c> and the development device bootstrap.</summary>
internal static class LoginFlow
{
    /// <summary>
    /// Signs in, registers the device when this machine has none on this deployment, and stores the tokens and
    /// the non-secret settings. Nothing is stored unless every step succeeded.
    /// </summary>
    public static async Task<DeviceId> SignInAsync(
        CliContext context,
        Uri apiUrl,
        string email,
        string password,
        string deviceName,
        CancellationToken cancellationToken)
    {
        var config = context.Config.Load();

        // A device id belongs to the deployment that issued it.
        var knownDevice = SameApi(config.ApiUrl, apiUrl) ? config.DeviceId : null;

        // Registration needs the user-scoped tokens that login returns. Holding them in memory until the
        // device-bound pair arrives means a failed registration leaves nothing signed in.
        var scratch = new InMemoryTokenStore();
        using var session = new ApiSession(context.CreateApi(apiUrl, scratch, null), config);

        TokenResponse tokens;
        try
        {
            tokens = await session.Api.LoginAsync(new LoginRequest(email, password, knownDevice), cancellationToken).ConfigureAwait(false);
        }
        catch (DriveApiException ex) when (knownDevice is not null && ex.Code == ErrorCodes.NotFound)
        {
            // The remembered device is gone from the server (or belongs to another account); start afresh.
            tokens = await session.Api.LoginAsync(new LoginRequest(email, password, null), cancellationToken).ConfigureAwait(false);
        }

        var deviceId = tokens.DeviceId;
        if (deviceId is null)
        {
            scratch.Save(ToStored(tokens, apiUrl));
            var registered = await session.Api.RegisterDeviceAsync(
                new RegisterDeviceRequest(DeviceId.New(), deviceName, context.PlatformName),
                cancellationToken).ConfigureAwait(false);
            tokens = registered.Tokens;
            deviceId = registered.Device.Id;
        }

        // Wait out any refresh of the previous session that is still in flight, then replace it.
        await using (await CredentialLock.AcquireAsync(context.Tokens, cancellationToken).ConfigureAwait(false))
        {
            // The tokens name the API they came from, so if the second write fails they are still never sent anywhere else.
            context.Tokens.Save(ToStored(tokens, apiUrl));
            context.Config.Save(new DriveConfig(apiUrl.GetLeftPart(UriPartial.Authority), deviceId, deviceName));
        }

        return deviceId.Value;
    }

    private static StoredTokens ToStored(TokenResponse tokens, Uri apiUrl) =>
        new(tokens.AccessToken, tokens.RefreshToken, tokens.AccessTokenExpiresAt, apiUrl.GetLeftPart(UriPartial.Authority));

    private static bool SameApi(string? stored, Uri current) =>
        stored is not null
        && Uri.TryCreate(stored, UriKind.Absolute, out var storedUri)
        && Uri.Compare(storedUri, current, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
}
