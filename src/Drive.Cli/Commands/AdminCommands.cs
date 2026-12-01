using System.CommandLine;
using Drive.Contracts.Auth;

namespace Drive.Cli.Commands;

internal static class AdminCommands
{
    public static Command Create(CliContext context)
    {
        var email = new Argument<string>("email") { Description = "Email address of the new user." };
        var admin = new Option<bool>("--admin") { Description = "Make the new user an administrator." };
        var add = new Command("add", "Create a user. Sign-up is closed, so this is how people get an account. Administrators only.") { email, admin };
        add.SetHandler(context, (parse, ct) => AddUserAsync(context, parse.GetRequiredValue(email), parse.GetValue(admin), ct));

        var user = new Command("user", "Manage users.");
        user.Subcommands.Add(add);

        var root = new Command("admin", "Administration commands.");
        root.Subcommands.Add(user);
        return root;
    }

    internal static async Task<int> AddUserAsync(CliContext context, string emailText, bool makeAdmin, CancellationToken cancellationToken)
    {
        var email = CommandHelpers.RequireEmail(emailText);

        var password = context.Console.ReadSecret($"Password for {email}: ");
        if (string.IsNullOrEmpty(password))
        {
            throw new UsageException("A password is required.");
        }

        // A typo here would create an account nobody can sign in to, so type it twice when a person is there to.
        if (context.Console.IsInputInteractive
            && !string.Equals(password, context.Console.ReadSecret("Repeat password: "), StringComparison.Ordinal))
        {
            throw new UsageException("The passwords do not match.");
        }

        using var session = ApiSession.Open(context);
        var user = await session.Api.CreateUserAsync(new CreateUserRequest(email, password, makeAdmin), cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Created {(user.IsAdmin ? "administrator" : "user")} {user.Email} ({user.Id}).");
        return ExitCodes.Success;
    }
}
