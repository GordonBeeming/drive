using Drive.Sync.Engine;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class DetachRaceTests
{
    [Fact]
    public async Task An_attach_while_a_detach_of_the_same_mount_tears_down_is_refused_never_undone_later()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("race");
        await server.SeedFileAsync(mount.Id, "f.txt", TestDevice.Random(200, seed: 1));
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        Exception? refused = null;

        // The old engine is out of the list but its teardown has not run: another client attaches the mount again now.
        device.Daemon.Steps = async step =>
        {
            if (step == "detach:released")
            {
                device.Daemon.Steps = null;
                try
                {
                    await device.AttachAsync(mount);
                }
                catch (SyncRequestException ex)
                {
                    refused = ex;
                }
            }
        };
        await device.Daemon.DetachAsync(mount.Id.ToString(), CancellationToken.None);

        if (refused is null)
        {
            // The attach was accepted, so it must still stand after the old detach finished and after a restart.
            await device.RestartAsync();
            Assert.Contains(device.Daemon.GetStatus(null, null).Mounts, m => m.MountId == mount.Id);
        }
        else
        {
            Assert.Contains("still being detached", refused.Message, StringComparison.Ordinal);
            await device.AttachAsync(mount);
            Assert.Contains(device.Daemon.GetStatus(null, null).Mounts, m => m.MountId == mount.Id);
        }
    }
}
