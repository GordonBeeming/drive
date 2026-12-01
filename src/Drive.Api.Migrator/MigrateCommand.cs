using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Contracts;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Drive.Api.Migrator;

/// <summary>
/// Applies pending migrations, then creates the first admin from configuration if no admin exists.
/// Safe to run twice: a second run applies nothing and finds the admin already there.
/// </summary>
public sealed class MigrateCommand(
    DriveDbContext db,
    UserManager<AppUser> users,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<MigrateCommand> logger)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Applied {Count} migration(s): {Migrations}", pending.Count, string.Join(", ", pending));

        if (await db.Users.AnyAsync(u => u.IsAdmin, ct).ConfigureAwait(false))
        {
            logger.LogInformation("An admin already exists; none created.");
            return 0;
        }

        var email = configuration[DriveEnvironment.BootstrapAdminEmail];
        var password = configuration[DriveEnvironment.BootstrapAdminPassword];
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning(
                "No admin exists and {Email} / {Password} are not set, so nobody can sign in yet.",
                DriveEnvironment.BootstrapAdminEmail,
                DriveEnvironment.BootstrapAdminPassword);
            return 0;
        }

        var (user, error, _) = await IdentitySetup.CreateUserAsync(users, email, password, isAdmin: true, clock).ConfigureAwait(false);
        if (user is null)
        {
            logger.LogError("The bootstrap admin was refused: {Reason}", error);
            return 1;
        }

        logger.LogInformation("Created the bootstrap admin {UserId}.", user.Id);
        return 0;
    }
}
