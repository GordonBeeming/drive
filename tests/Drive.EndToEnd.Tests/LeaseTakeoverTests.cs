using Drive.EndToEnd.Tests.Harness;

namespace Drive.EndToEnd.Tests;

/// <summary>Two devices against the real API: a lease taken from a device while its edit waits to be declared.</summary>
[Collection(E2ECollection.Name)]
public sealed class LeaseTakeoverTests(E2EHost host)
{
    [Fact]
    public async Task An_edit_declared_after_another_device_took_the_lease_becomes_a_conflict_copy_never_a_version()
    {
        await using var s = await Scenario.StartAsync(host);
        var original = Machine.Random(3000);
        s.A.Write("held.txt", original);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("held.txt") == 1 && s.A.StateOf("held.txt") == "hot", "the first upload", context: s.A.Context);
        var node = await s.FindAsync("held.txt") ?? throw new InvalidOperationException("No node.");

        // b takes the lease (and commits nothing) at the moment a's declare is about to go out; a's feed has not told it.
        var taken = 0;
        s.A.Handler.BeforeSend = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/uploads/batch", StringComparison.Ordinal)
                && Interlocked.Exchange(ref taken, 1) == 0)
            {
                await s.B.Client.RequestLeaseAsync(node.Id, ct);
            }
        };
        var edit = Machine.Random(3500);
        File.WriteAllBytes(s.A.PathOf("held.txt"), edit);

        string? copy = null;
        await Waiting.UntilAsync(
            () => (copy = Directory.GetFiles(s.A.Root, "held (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault()) is not null,
            "the edit to be kept as a conflict copy",
            context: s.A.Context);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync(copy!) == 1, "the copy on the server", context: s.A.Context);

        Assert.Equal(1, Volatile.Read(ref taken));
        Assert.Equal(edit, await s.ServerContentAsync(copy!));
        Assert.Equal(original, await s.ServerContentAsync("held.txt"));
        Assert.Equal(1, await s.VersionOfAsync("held.txt"));
        Assert.Equal(1, s.VersionRows(node.Id.ToString()));
    }
}
