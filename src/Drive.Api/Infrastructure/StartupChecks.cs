using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Drive.Api.Infrastructure;

/// <summary>
/// The settings the API cannot run without, named once, with the environment variable each one is set through.
/// Checked at start so a missing one stops the process with a message that names it, instead of failing the first
/// request that needs it.
/// </summary>
public static class StartupChecks
{
    /// <summary>The configuration key and its environment variable name, for each required setting.</summary>
    public static readonly IReadOnlyList<(string Key, string Environment)> Required =
    [
        ("Drive:Auth:SigningKey", "Drive__Auth__SigningKey"),
        ("ConnectionStrings:drivedb", "ConnectionStrings__drivedb"),
        ("ConnectionStrings:blobs", "ConnectionStrings__blobs"),
    ];

    /// <summary>Optional settings a deployment should still set; the environment variable names are listed here for the same reason.</summary>
    public static readonly IReadOnlyList<(string Key, string Environment)> Recommended =
    [
        ("Drive:Auth:PreviousSigningKey", "Drive__Auth__PreviousSigningKey"),
    ];

    /// <summary>
    /// Fails with every missing setting named. In Production the trusted proxy list is required too: without it every
    /// client shares the address of the proxy in front of the API, and a few hundred junk requests a minute would stop
    /// every device from refreshing its token. Development and tests need no proxy.
    /// </summary>
    public static void Validate(IConfiguration configuration, IHostEnvironment? environment = null)
    {
        var missing = Required
            .Where(r => string.IsNullOrWhiteSpace(configuration[r.Key]))
            .Select(r => $"{r.Key} (environment variable {r.Environment})")
            .ToList();
        if (environment?.IsProduction() == true && string.IsNullOrWhiteSpace(configuration["Drive:RateLimit:TrustedProxies:0"]))
        {
            missing.Add("Drive:RateLimit:TrustedProxies:0 (environment variable Drive__RateLimit__TrustedProxies__0), "
                + "the address range the proxy in front of the API connects from, which Production needs so each client is limited on its own address");
        }

        // Every entry must be a range or an address: one that cannot be read would trust nobody while the check above passes.
        var unreadable = configuration.GetSection("Drive:RateLimit:TrustedProxies").GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v) && !ClientAddress.TryParseRange(v, out _, out _))
            .ToList();
        if (unreadable.Count > 0)
        {
            missing.Add("Drive:RateLimit:TrustedProxies entries that are not an address or a CIDR range: " + string.Join(", ", unreadable.Select(u => $"'{u}'")));
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException("The API cannot start without: " + string.Join("; ", missing) + ".");
        }
    }

    public static IReadOnlyList<string> MissingRecommended(IConfiguration configuration) =>
        Recommended.Where(r => string.IsNullOrWhiteSpace(configuration[r.Key])).Select(r => r.Key).ToList();
}
