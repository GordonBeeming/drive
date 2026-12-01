using Drive.Api.Data;
using Drive.Contracts.Errors;
using Microsoft.AspNetCore.Identity;
using System.Net.Mail;

namespace Drive.Api.Auth;

public static class IdentitySetup
{
    /// <summary>Identity services shared by the API and the migrator, which creates the first admin.</summary>
    public static IServiceCollection AddDriveIdentity(this IServiceCollection services)
    {
        services.AddIdentityCore<AppUser>(options =>
            {
                options.Password.RequiredLength = 12;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = false;
                options.User.RequireUniqueEmail = true;
                options.Lockout.MaxFailedAccessAttempts = 8;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.Lockout.AllowedForNewUsers = true;
            })
            .AddEntityFrameworkStores<DriveDbContext>();
        return services;
    }

    public static bool IsPlausibleEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email)
        && email.Length <= 256
        && MailAddress.TryCreate(email, out var parsed)
        && parsed.Address == email;

    /// <summary>Creates a user, or returns the reason it was refused as caller-safe text.</summary>
    public static async Task<(AppUser? User, string? Error, string? Code)> CreateUserAsync(
        UserManager<AppUser> users,
        string email,
        string password,
        bool isAdmin,
        TimeProvider clock)
    {
        if (!IsPlausibleEmail(email))
        {
            return (null, "The email address is not valid.", ErrorCodes.InvalidRequest);
        }

        if (await users.FindByEmailAsync(email).ConfigureAwait(false) is not null)
        {
            return (null, "A user with this email already exists.", ErrorCodes.AlreadyExists);
        }

        var user = new AppUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            Email = email,
            IsAdmin = isAdmin,
            CreatedAt = clock.GetUtcNow(),
        };

        var result = await users.CreateAsync(user, password).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return (user, null, null);
        }

        // Identity's descriptions are about the password rules, which the caller needs to see.
        var detail = string.Join(' ', result.Errors.Select(e => e.Description));
        var code = result.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName")
            ? ErrorCodes.AlreadyExists
            : ErrorCodes.InvalidRequest;
        return (null, detail, code);
    }
}
