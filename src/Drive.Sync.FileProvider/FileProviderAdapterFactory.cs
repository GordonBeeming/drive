using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Native;
using Drive.Sync.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.FileProvider;

/// <summary>Builds the File Provider adapter for each mount attached through the macOS host app.</summary>
public sealed class FileProviderAdapterFactory : IPlatformAdapterFactory, IAsyncDisposable
{
    private readonly FileProviderRuntime _runtime;

    /// <summary>Creates the factory. Sockets and the helper start when the first mount starts.</summary>
    public FileProviderAdapterFactory(FileProviderOptions? options = null, ILoggerFactory? loggerFactory = null)
        : this(new FileProviderRuntime(options ?? FileProviderOptions.FromEnvironment(), loggerFactory, null, null, null))
    {
    }

    internal FileProviderAdapterFactory(FileProviderRuntime runtime) => _runtime = runtime;

    /// <summary>Creates a factory over a stand-in host app and file system, for tests.</summary>
    internal static FileProviderAdapterFactory ForTesting(
        FileProviderOptions options, IHostBridge host, IDomainFileSystem fileSystem, ILoggerFactory? loggerFactory = null, TimeProvider? time = null) =>
        new(new FileProviderRuntime(options, loggerFactory, host, fileSystem, time));

    internal FileProviderRuntime Runtime => _runtime;

    /// <summary>The adapter most recently created, for tests.</summary>
    internal FileProviderAdapter? LastAdapter { get; private set; }

    /// <inheritdoc />
    public IPlatformAdapter Create(PlatformAdapterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var adapter = new FileProviderAdapter(context, _runtime);
        LastAdapter = adapter;
        return adapter;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _runtime.DisposeAsync();
}

/// <summary>Registration of the File Provider adapter with the host's services.</summary>
public static class FileProviderServiceCollectionExtensions
{
    /// <summary>Registers <see cref="FileProviderAdapterFactory"/> as the platform adapter factory.</summary>
    public static IServiceCollection AddFileProviderAdapter(this IServiceCollection services, Action<FileProviderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IPlatformAdapterFactory>(provider =>
        {
            var options = FileProviderOptions.FromEnvironment();
            configure?.Invoke(options);
            return new FileProviderAdapterFactory(options, provider.GetService<ILoggerFactory>());
        });
        return services;
    }
}
