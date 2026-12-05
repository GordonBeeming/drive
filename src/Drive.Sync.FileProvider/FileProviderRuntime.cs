using System.Diagnostics;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Native;
using Drive.Sync.FileProvider.Wire;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Sync.FileProvider;

/// <summary>
/// What every File Provider mount of one daemon shares: the socket the extension reaches, the helper that does what
/// only the host app can, and how the user-visible folder is read. Started the first time a mount needs it, so
/// building the adapters costs nothing and a missing host app only fails the mounts that use it.
/// </summary>
internal sealed class FileProviderRuntime : IAsyncDisposable
{
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly ILoggerFactory _loggerFactory;
    private IHostBridge? _host;
    private ExtensionServer? _server;
    private bool _started;
    private int _disposed;

    public FileProviderRuntime(
        FileProviderOptions options, ILoggerFactory? loggerFactory, IHostBridge? host, IDomainFileSystem? fileSystem, TimeProvider? time)
    {
        Options = options;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _host = host;
        FileSystem = fileSystem ?? (OperatingSystem.IsMacOS() ? new DarwinDomainFileSystem() : new PlainDomainFileSystem());
        Time = time ?? TimeProvider.System;
    }

    public bool IsStarted => _started;

    public FileProviderOptions Options { get; }

    public IDomainFileSystem FileSystem { get; }

    public TimeProvider Time { get; }

    public ILoggerFactory LoggerFactory => _loggerFactory;

    public IHostBridge Host => _host ?? throw new InvalidOperationException("The File Provider runtime is not started.");

    public ExtensionServer Server => _server ?? throw new InvalidOperationException("The File Provider runtime is not started.");

    /// <summary>The socket path the extension is told about; null until the group container is known.</summary>
    public string? ExtensionSocketPath { get; private set; }

    /// <summary>Starts the sockets and the helper, once.</summary>
    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (_started)
        {
            return;
        }

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            var container = Options.GroupContainer ?? await AskHostAppForContainerAsync(ct).ConfigureAwait(false);
            Directory.CreateDirectory(container);
            ExtensionSocketPath = Path.Combine(container, FileProviderOptions.ExtensionSocketName);

            var server = new ExtensionServer(ExtensionSocketPath, _loggerFactory.CreateLogger("Drive.Sync.FileProvider.Extension"));
            server.Start();
            _server = server;

            if (_host is null)
            {
                var bridge = new HostHelperBridge(
                    new HostHelperOptions
                    {
                        SocketPath = Path.Combine(container, FileProviderOptions.HelperSocketName),
                        HostExecutable = Options.SuperviseHelper ? Options.HostExecutable : null,
                    },
                    _loggerFactory.CreateLogger("Drive.Sync.FileProvider.Host"));
                bridge.Start();
                _host = bridge;
            }

            _started = true;
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// The group container exists only after a process that holds the app group entitlement has asked for it, and
    /// its name carries the signing team's prefix, which is not written down anywhere the daemon reads. The host
    /// app knows both, so it is asked.
    /// </summary>
    private async Task<string> AskHostAppForContainerAsync(CancellationToken ct)
    {
        var executable = Options.HostExecutable;
        if (!File.Exists(executable))
        {
            throw new InvalidOperationException(
                $"The Drive host app was not found at '{Options.HostApp}'. Install it, or set {FileProviderOptions.HostAppVariable} to its location.");
        }

        var info = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("socket-path");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("The host app did not start.");
        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"The host app could not find the app group container: {error.Trim()}");
        }

        var socket = output.Trim();
        return Path.GetDirectoryName(socket) ?? throw new InvalidOperationException($"The host app reported an unusable socket path '{socket}'.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }

        if (_host is not null)
        {
            await _host.DisposeAsync().ConfigureAwait(false);
        }

        _startGate.Dispose();
    }
}
