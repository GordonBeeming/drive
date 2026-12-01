using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.EndToEnd.Tests.Harness;

namespace Drive.EndToEnd.Tests;

[Collection(E2ECollection.Name)]
public sealed class AccessTests(E2EHost host)
{
    [Fact]
    public async Task A_user_with_no_membership_cannot_see_the_mount_through_the_client()
    {
        await using var s = await Scenario.StartAsync(host);
        s.A.Write("secret.txt", Machine.Random(100));
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("secret.txt") == 1, "the file on the server", context: s.A.Context);

        var carol = await TestUser.CreateAsync(host.Api, "carol");
        await using var c = new Machine(host, carol, "c");
        await c.StartAsync();

        var node = await s.FindAsync("secret.txt");
        var missing = await Assert.ThrowsAsync<DriveApiException>(() => c.Client.GetMountAsync(s.Mount.Id, CancellationToken.None));
        Assert.Equal(ErrorCodes.NotFound, missing.Code);
        var changes = await Assert.ThrowsAsync<DriveApiException>(() => c.Client.GetChangesAsync(s.Mount.Id, 0, null, CancellationToken.None));
        Assert.Equal(ErrorCodes.NotFound, changes.Code);
        var file = await Assert.ThrowsAsync<DriveApiException>(() => c.Client.GetNodeAsync(node!.Id, CancellationToken.None));
        Assert.Equal(ErrorCodes.NotFound, file.Code);
        Assert.Empty((await c.Client.ListMountsAsync(CancellationToken.None)).Items);

        // The daemon cannot attach what it cannot see, and nothing lands in its folder.
        await Assert.ThrowsAnyAsync<Exception>(() => c.AttachAsync(s.Mount));
        Assert.Empty(Directory.GetFileSystemEntries(c.Root));
    }

    private async Task<(Scenario Scenario, Machine Reader, byte[] Content)> StartWithReaderAsync()
    {
        var s = await Scenario.StartAsync(host);
        var content = Machine.Random(5000);
        s.A.Write("shared.txt", content);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("shared.txt") == 1, "the file on the server", context: s.A.Context);

        var dave = await TestUser.CreateAsync(host.Api, "dave");
        await s.Alice.ShareAsync(s.Mount, dave, MountRole.Reader);
        var d = new Machine(host, dave, "d");
        await d.StartAsync();
        await d.AttachAsync(s.Mount);
        await Waiting.UntilAsync(() => d.Exists("shared.txt"), "the placeholder on d", context: d.Context);
        return (s, d, content);
    }

    [Fact]
    public async Task A_readers_local_changes_are_refused_and_show_as_failures_and_the_server_is_untouched()
    {
        var (s, d, content) = await StartWithReaderAsync();
        await using var scenario = s;
        await using var reader = d;

        reader.Write("new.txt", Machine.Random(100));

        await Waiting.UntilAsync(
            () => reader.Status().Failed.Any(f => f.Path == "new.txt"),
            "the refused file to show as a failure",
            context: () => reader.Context() + " " + string.Join("; ", reader.Status().Failed.Select(f => $"{f.Path}: {f.Reason}")));
        Assert.Contains("insufficient_role", reader.Status().Failed.Single(f => f.Path == "new.txt").Reason);
        Assert.Null(await s.FindAsync("new.txt"));
        Assert.Equal(content, await s.ServerContentAsync("shared.txt"));
    }

    [KnownBugFact("Drive.Sync: hydrating asks for a lease, and the API (correctly) refuses one to a Reader, so a Reader cannot pull what it may download.")]
    public async Task A_reader_can_pull_and_a_local_edit_of_what_it_pulled_is_refused()
    {
        var (s, d, content) = await StartWithReaderAsync();
        await using var scenario = s;
        await using var reader = d;

        await reader.PullAsync("shared.txt");
        Assert.Equal(content, reader.Read("shared.txt"));

        reader.Write("shared.txt", Machine.Random(5000));

        await Waiting.UntilAsync(
            () => reader.Status().Failed.Any(f => f.Path == "shared.txt"),
            "the refused edit to show as a failure",
            context: reader.Context);
        Assert.Equal(1, await s.VersionOfAsync("shared.txt"));
        Assert.Equal(content, await s.ServerContentAsync("shared.txt"));
    }
}
