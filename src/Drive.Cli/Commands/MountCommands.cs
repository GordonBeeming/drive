using System.CommandLine;
using Drive.Cli.Output;
using Drive.Cli.Paths;
using Drive.Contracts;
using Drive.Contracts.Mounts;

namespace Drive.Cli.Commands;

internal static class MountCommands
{
    private static readonly string[] RoleNames = ["reader", "writer", "owner"];

    public static Command Create(CliContext context)
    {
        var mount = new Command("mount", "Create mounts and manage who can use them.");
        mount.Subcommands.Add(CreateCreate(context));
        mount.Subcommands.Add(CreateList(context));
        mount.Subcommands.Add(CreateShare(context));
        mount.Subcommands.Add(CreateMembers(context));
        mount.Subcommands.Add(CreateUnshare(context));
        return mount;
    }

    private static Command CreateCreate(CliContext context)
    {
        var name = new Argument<string>("name") { Description = "Name of the new mount. It cannot contain ':'." };
        var create = new Command("create", "Create a mount that only you can see.") { name };
        create.SetHandler(context, (parse, ct) => CreateMountAsync(context, parse.GetRequiredValue(name), ct));
        return create;
    }

    private static Command CreateList(CliContext context)
    {
        var json = CommandHelpers.JsonOption();
        var list = new Command("list", "List the mounts you can use.") { json };
        list.SetHandler(context, (parse, ct) => ListAsync(context, parse.GetValue(json), ct));
        return list;
    }

    private static Command CreateShare(CliContext context)
    {
        var mount = MountArgument();
        var email = new Argument<string>("email") { Description = "Email of the user to share with." };
        var role = new Option<string>("--role")
        {
            Description = "What they may do: reader, writer or owner.",
            Required = true,
        };
        role.AcceptOnlyFromAmong(StringComparer.OrdinalIgnoreCase, RoleNames);
        var share = new Command("share", "Give a user a role in a mount, or change theirs. Owners only.") { mount, email, role };
        share.SetHandler(context, (parse, ct) =>
            ShareAsync(context, parse.GetRequiredValue(mount), parse.GetRequiredValue(email), parse.GetRequiredValue(role), ct));
        return share;
    }

    private static Command CreateMembers(CliContext context)
    {
        var mount = MountArgument();
        var json = CommandHelpers.JsonOption();
        var members = new Command("members", "List who has access to a mount.") { mount, json };
        members.SetHandler(context, (parse, ct) => MembersAsync(context, parse.GetRequiredValue(mount), parse.GetValue(json), ct));
        return members;
    }

    private static Command CreateUnshare(CliContext context)
    {
        var mount = MountArgument();
        var email = new Argument<string>("email") { Description = "Email of the user to remove." };
        var unshare = new Command("unshare", "Remove a user's access to a mount. Owners only.") { mount, email };
        unshare.SetHandler(context, (parse, ct) => UnshareAsync(context, parse.GetRequiredValue(mount), parse.GetRequiredValue(email), ct));
        return unshare;
    }

    private static Argument<string> MountArgument() => new("mount") { Description = "Mount name or id." };

    internal static async Task<int> CreateMountAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        var trimmed = CommandHelpers.RequireText(name, "The mount name", DriveLimits.MountNameMaxLength);
        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            throw new UsageException("A mount name cannot contain ':', which separates a mount from a path.");
        }

        using var session = ApiSession.Open(context);
        var mount = await session.Api.CreateMountAsync(new CreateMountRequest(MountId.New(), trimmed), cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Created mount '{mount.Name}' ({mount.Id}).");
        return ExitCodes.Success;
    }

    internal static async Task<int> ListAsync(CliContext context, bool json, CancellationToken cancellationToken)
    {
        using var session = ApiSession.Open(context);
        var mounts = await session.Api.ListMountsAsync(cancellationToken).ConfigureAwait(false);

        if (json)
        {
            CommandHelpers.WriteJson(context, mounts, CliJsonContext.Default.MountList);
            return ExitCodes.Success;
        }

        if (mounts.Items.Count == 0)
        {
            context.Console.Out.WriteLine("No mounts yet. Create one with 'drive mount create <name>'.");
            return ExitCodes.Success;
        }

        var rows = mounts.Items
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => (IReadOnlyList<string>)[m.Name, RoleName(m.Role), m.Id.ToString()])
            .ToList();
        context.Console.Out.Write(Formatting.Table(["NAME", "ROLE", "ID"], rows));
        return ExitCodes.Success;
    }

    internal static async Task<int> ShareAsync(CliContext context, string mountRef, string emailText, string roleText, CancellationToken cancellationToken)
    {
        var email = CommandHelpers.RequireEmail(emailText);
        var role = ParseRole(roleText);

        using var session = ApiSession.Open(context);
        var mount = await MountResolver.ResolveAsync(session.Api, mountRef, cancellationToken).ConfigureAwait(false);
        var member = await session.Api.ShareMountAsync(mount.Id, new ShareMountRequest(email, role), cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"{member.Email} is now {RoleName(member.Role)} of '{mount.Name}'.");
        return ExitCodes.Success;
    }

    internal static async Task<int> MembersAsync(CliContext context, string mountRef, bool json, CancellationToken cancellationToken)
    {
        using var session = ApiSession.Open(context);
        var mount = await MountResolver.ResolveAsync(session.Api, mountRef, cancellationToken).ConfigureAwait(false);
        var members = await session.Api.ListMembersAsync(mount.Id, cancellationToken).ConfigureAwait(false);

        if (json)
        {
            CommandHelpers.WriteJson(context, members, CliJsonContext.Default.MemberList);
            return ExitCodes.Success;
        }

        var rows = members.Items
            .OrderByDescending(m => m.Role)
            .ThenBy(m => m.Email, StringComparer.OrdinalIgnoreCase)
            .Select(m => (IReadOnlyList<string>)[m.Email, RoleName(m.Role)])
            .ToList();
        context.Console.Out.Write(Formatting.Table(["EMAIL", "ROLE"], rows));
        return ExitCodes.Success;
    }

    internal static async Task<int> UnshareAsync(CliContext context, string mountRef, string emailText, CancellationToken cancellationToken)
    {
        var email = CommandHelpers.RequireEmail(emailText);

        using var session = ApiSession.Open(context);
        var mount = await MountResolver.ResolveAsync(session.Api, mountRef, cancellationToken).ConfigureAwait(false);
        var members = await session.Api.ListMembersAsync(mount.Id, cancellationToken).ConfigureAwait(false);
        var member = members.Items.FirstOrDefault(m => string.Equals(m.Email, email, StringComparison.OrdinalIgnoreCase))
            ?? throw new CommandFailedException($"{email} is not a member of '{mount.Name}'.");

        await session.Api.RemoveMemberAsync(mount.Id, member.UserId, cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Removed {member.Email} from '{mount.Name}'.");
        return ExitCodes.Success;
    }

    internal static MountRole ParseRole(string text) => text.ToLowerInvariant() switch
    {
        "reader" => MountRole.Reader,
        "writer" => MountRole.Writer,
        "owner" => MountRole.Owner,
        _ => throw new UsageException($"'{text}' is not a role. Use reader, writer or owner."),
    };

    internal static string RoleName(MountRole role) => role switch
    {
        MountRole.Reader => "reader",
        MountRole.Writer => "writer",
        MountRole.Owner => "owner",
        _ => role.ToString(),
    };
}
