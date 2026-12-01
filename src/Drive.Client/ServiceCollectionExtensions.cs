using Drive.Client.Storage;
using Drive.Contracts.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Drive.Client;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IDriveApi"/> as a singleton client for <paramref name="baseAddress"/>, using
    /// the token store registered as <see cref="ITokenStore"/> or, when there is none, the platform default.
    /// </summary>
    public static IServiceCollection AddDriveApiClient(
        this IServiceCollection services,
        Uri baseAddress,
        Action<DriveClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(baseAddress);

        services.TryAddSingleton(_ => DrivePaths.ForCurrentUser());
        services.TryAddSingleton(sp => TokenStoreFactory.Create(sp.GetRequiredService<DrivePaths>()));
        services.AddSingleton<IDriveApi>(sp =>
        {
            var options = new DriveClientOptions();
            configure?.Invoke(options);
            return DriveApiClient.Create(
                baseAddress,
                sp.GetRequiredService<ITokenStore>(),
                options,
                sp.GetService<ILoggerFactory>()?.CreateLogger<DriveApiClient>());
        });

        return services;
    }
}
