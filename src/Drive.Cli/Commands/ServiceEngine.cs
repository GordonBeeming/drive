using Microsoft.Extensions.DependencyInjection;

namespace Drive.Cli.Commands;

/// <summary>The single place the sync engine joins the <c>drive service run</c> host.</summary>
internal static class ServiceEngine
{
    public static IServiceCollection RegisterEngine(IServiceCollection services, CliContext context)
    {
        services.AddSingleton(context);
        services.AddHostedService<DaemonHost>();
        return services;
    }
}
