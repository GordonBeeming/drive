using System.CommandLine;
using Drive.Client;
using Drive.Client.Storage;
using Drive.Cli.Output;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;

namespace Drive.Cli.Commands;

internal static class AuthCommands
{
    public static IEnumerable<Command> Create(CliContext context)
    {
        yield return CreateLogin(context);
        yield return CreateLogout(context);
        yield return CreateWhoAmI(context);
    }

    private static Command CreateLogin(CliContext context)
    {
        var api = new Option<string?>("--api") { Description = "Base address of the Drive API, such as https://drive.example.com. Remembered after a successful sign-in." };
        var email = new Option<string?>("--email") { Description = "Email to sign in with. Prompted for when omitted." };
        var login = new Command("login", "Sign in and register this machine as a device. The password is read without echo, or from stdin when input is piped.")
        {
            api,
            email,
        };
        login.SetHandler(context, (parse, ct) => LoginAsync(context, parse.GetValue(api), parse.GetValue(email), ct));
        return login;
    }

    private static Command CreateLogout(CliContext context)
    {
        var logout = new Command("logout", "Sign out and forget this machine's tokens. The device stays registered for the next sign-in.");
        logout.SetHandler(context, (_, ct) => LogoutAsync(context, ct));
        return logout;
    }

    private static Command CreateWhoAmI(CliContext context)
    {
        var json = CommandHelpers.JsonOption();
        var whoami = new Command("whoami", "Show who is signed in on this machine.") { json };
        whoami.SetHandler(context, (parse, ct) => WhoAmIAsync(context, parse.GetValue(json), ct));
        return whoami;
    }

    internal static async Task<int> LoginAsync(CliContext context, string? apiOption, string? emailOption, CancellationToken cancellationToken)
    {
        var config = context.Config.Load();
        var apiText = apiOption ?? context.Environment(DriveEnvironment.ApiUrl) ?? config.ApiUrl
            ?? throw new UsageException("No API address. Pass --api <url>; it is remembered after a successful sign-in.");
        var apiUrl = ApiUrl.Parse(apiText);

        var email = emailOption;
        if (email is null)
        {
            email = context.Console.IsInputInteractive
                ? context.Console.Prompt("Email: ")
                : throw new UsageException("--email is required when input is not a terminal.");
        }

        email = CommandHelpers.RequireEmail(email);

        var password = context.Console.ReadSecret("Password: ");
        if (string.IsNullOrEmpty(password))
        {
            throw new UsageException("A password is required.");
        }

        var deviceName = CommandHelpers.RequireText(
            context.Environment(DriveEnvironment.DeviceName) ?? config.DeviceName ?? context.MachineName,
            "The device name",
            DriveLimits.DeviceNameMaxLength);

        // A device id belongs to the deployment that issued it.
        var knownDevice = SameApi(config.ApiUrl, apiUrl) ? config.DeviceId : null;

        // Registration needs the user-scoped tokens that login returns. Holding them in memory until the
        // device-bound pair arrives means a failed registration leaves nothing signed in.
        var scratch = new InMemoryTokenStore();
        using var session = new ApiSession(context.CreateApi(apiUrl, scratch), config);

        TokenResponse tokens;
        try
        {
            tokens = await session.Api.LoginAsync(new LoginRequest(email, password, knownDevice), cancellationToken).ConfigureAwait(false);
        }
        catch (DriveApiException ex) when (knownDevice is not null && ex.Code == ErrorCodes.NotFound)
        {
            // The remembered device is gone from the server (or belongs to another account); start afresh.
            knownDevice = null;
            tokens = await session.Api.LoginAsync(new LoginRequest(email, password, null), cancellationToken).ConfigureAwait(false);
        }

        var deviceId = tokens.DeviceId;
        if (deviceId is null)
        {
            scratch.Save(ToStored(tokens));
            var registered = await session.Api.RegisterDeviceAsync(
                new RegisterDeviceRequest(DeviceId.New(), deviceName, context.PlatformName),
                cancellationToken).ConfigureAwait(false);
            tokens = registered.Tokens;
            deviceId = registered.Device.Id;
        }

        context.Tokens.Save(ToStored(tokens));
        context.Config.Save(new DriveConfig(apiUrl.GetLeftPart(UriPartial.Authority), deviceId, deviceName));

        context.Console.Out.WriteLine($"Signed in as {email} on device '{deviceName}' ({deviceId}).");
        return ExitCodes.Success;
    }

    internal static async Task<int> LogoutAsync(CliContext context, CancellationToken cancellationToken)
    {
        var tokens = context.Tokens.Load();
        if (tokens is null)
        {
            context.Console.Out.WriteLine("Not signed in.");
            return ExitCodes.Success;
        }

        var config = context.Config.Load();
        var apiUrl = context.Environment(DriveEnvironment.ApiUrl) ?? config.ApiUrl;
        string? warning = null;

        if (!string.IsNullOrWhiteSpace(apiUrl))
        {
            try
            {
                using var session = new ApiSession(context.CreateApi(ApiUrl.Parse(apiUrl), context.Tokens), config);
                await session.Api.LogoutAsync(new LogoutRequest(tokens.RefreshToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DriveApiException or DriveConnectionException)
            {
                // The local tokens are cleared regardless: someone signing out wants this machine
                // forgotten even when the server cannot be reached. The refresh token expires on its own.
                warning = $"the server could not revoke the session ({ex.Message})";
            }
        }

        context.Tokens.Clear();
        context.Console.Out.WriteLine("Signed out.");
        if (warning is not null)
        {
            context.Console.Error.WriteLine($"warning: {warning}");
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> WhoAmIAsync(CliContext context, bool json, CancellationToken cancellationToken)
    {
        using var session = ApiSession.Open(context);
        var me = await session.Api.WhoAmIAsync(cancellationToken).ConfigureAwait(false);

        if (json)
        {
            CommandHelpers.WriteJson(context, me, CliJsonContext.Default.WhoAmIResponse);
            return ExitCodes.Success;
        }

        var role = me.IsAdmin ? "admin" : "user";
        context.Console.Out.WriteLine($"{me.Email} ({role})");
        context.Console.Out.WriteLine($"Device: {session.Config.DeviceName ?? "unnamed"} ({me.DeviceId?.ToString() ?? "none"})");
        context.Console.Out.WriteLine($"API:    {context.Environment(DriveEnvironment.ApiUrl) ?? session.Config.ApiUrl}");
        return ExitCodes.Success;
    }

    private static StoredTokens ToStored(TokenResponse tokens) =>
        new(tokens.AccessToken, tokens.RefreshToken, tokens.AccessTokenExpiresAt);

    private static bool SameApi(string? stored, Uri current) =>
        stored is not null
        && Uri.TryCreate(stored, UriKind.Absolute, out var storedUri)
        && Uri.Compare(storedUri, current, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
}
