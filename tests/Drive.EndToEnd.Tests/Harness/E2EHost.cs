using Drive.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Drive.EndToEnd.Tests.Harness;

/// <summary>
/// The real API on a real loopback port, with a fresh SQL Server database and blob container, shared by
/// every scenario. The clock is real time: daemons refresh tokens and hold feed requests against it.
/// </summary>
public sealed class E2EHost : IAsyncLifetime
{
    public ApiFactory Api { get; } = new(null, systemClock: true);

    public Uri BaseAddress { get; private set; } = new("http://localhost/");

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)Api).InitializeAsync();
        Api.UseKestrel(0);
        Api.StartServer();
        var addresses = Api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses
            ?? throw new InvalidOperationException("The server reports no addresses.");
        BaseAddress = new Uri(addresses.First().Replace("[::]", "localhost", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal));
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)Api).DisposeAsync();
}

[CollectionDefinition(Name)]
public sealed class E2ECollection : ICollectionFixture<E2EHost>
{
    public const string Name = "end-to-end";
}
