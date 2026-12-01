using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Client;

namespace Drive.Cli;

/// <summary>An API client for the signed-in user, disposed with the command that opened it.</summary>
internal sealed class ApiSession : IDisposable
{
    public ApiSession(IDriveApi api, DriveConfig config)
    {
        Api = api;
        Config = config;
    }

    public IDriveApi Api { get; }

    public DriveConfig Config { get; }

    /// <summary>
    /// Opens a session, or throws <see cref="NotSignedInException"/> before any network call when there
    /// are no tokens or no API address to send them to.
    /// </summary>
    public static ApiSession Open(CliContext context)
    {
        var config = context.Config.Load();
        var apiUrl = context.Environment(DriveEnvironment.ApiUrl) ?? config.ApiUrl;
        if (context.Tokens.Load() is null || string.IsNullOrWhiteSpace(apiUrl))
        {
            throw new NotSignedInException("Not signed in. Run 'drive login --api <url>'.");
        }

        return new ApiSession(context.CreateApi(ApiUrl.Parse(apiUrl), context.Tokens, null), config);
    }

    public void Dispose()
    {
        if (Api is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
