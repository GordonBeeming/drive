using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

/// <summary>What every mount engine of one daemon shares.</summary>
internal sealed class SyncContext(
    IDriveApi api,
    StateStore store,
    DriveSyncOptions options,
    ILoggerFactory loggerFactory,
    DeviceId deviceId,
    string tempDirectory)
{
    public IDriveApi Api { get; } = api;

    public StateStore Store { get; } = store;

    public DriveSyncOptions Options { get; } = options;

    public ILoggerFactory LoggerFactory { get; } = loggerFactory;

    public DeviceId DeviceId { get; } = deviceId;

    /// <summary>Where downloads are assembled before an adapter takes them.</summary>
    public string TempDirectory { get; } = tempDirectory;

    public long NowMs => Options.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    public DateTimeOffset Now => Options.TimeProvider.GetUtcNow();
}
