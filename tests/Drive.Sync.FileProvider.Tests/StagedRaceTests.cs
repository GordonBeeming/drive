using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>
/// A decision about a row, made from a read taken before a slow step, must not discard what the system delivered in the
/// meantime. Each test lets a delivery in at the point where the old code had already decided.
/// </summary>
public sealed class StagedRaceTests(MountFixture mount) : IClassFixture<MountFixture>
{
    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private async Task<(Wire.WireItem Item, string Path)> CleanFileAsync(string name, byte[] content)
    {
        await File.WriteAllBytesAsync(mount.System.FullPath(name), content);
        var item = await mount.Extension.CreateAsync(WireIds.Root, name, content);
        await Wait.UntilAsync(() => mount.ServerVersion(name) == 1, $"{name} on the server");
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, name)).Path?.State == "hot", $"{name} clean");
        return (item, name);
    }

    [Fact]
    public async Task A_save_delivered_after_the_poll_read_the_pending_row_is_not_replaced_by_the_folder_copy()
    {
        var (item, name) = await CleanFileAsync("poll-race.txt", TestDevice.Random(2000, 61));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.OurDevice && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        var delivered = TestDevice.Random(2100, 62);
        var inFolder = TestDevice.Random(2200, 63);
        var landed = 0;
        try
        {
            // The folder copy is older than the first delivery, so the delivery stands until a newer save shows up.
            File.SetLastWriteTimeUtc(mount.System.FullPath(name), DateTime.UtcNow.AddSeconds(-300));
            await mount.Extension.ModifyContentsAsync(item.Id, TestDevice.Random(2050, 64), item.ContentVersion, Now() - 60);
            // The newest delivery arrives after a look at the folder has read the row and hashed the folder copy. The mount's
            // own poll may be the one that looks, so the delivery waits for a look that has read this copy.
            var copyHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(inFolder));
            mount.Adapter.AfterPendingRead = hash =>
            {
                if (hash == copyHash && Interlocked.Exchange(ref landed, 1) == 0)
                {
                    mount.Extension.ModifyContentsAsync(item.Id, delivered, null, Now()).GetAwaiter().GetResult();
                }
            };
            await File.WriteAllBytesAsync(mount.System.FullPath(name), inFolder);
            await mount.Adapter.OnWatchedPathAsync(name, CancellationToken.None);
            await Wait.UntilAsync(() => Volatile.Read(ref landed) == 1, "a look at the folder that the delivery interleaved with");
            gate.TrySetResult();

            await Wait.UntilAsync(
                () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(delivered) == true, "the newest delivery on the server");
        }
        finally
        {
            mount.Adapter.AfterPendingRead = null;
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }

    [Fact]
    public async Task A_save_delivered_while_the_system_evicts_the_file_is_kept_and_uploaded()
    {
        var (item, name) = await CleanFileAsync("evict-race.txt", TestDevice.Random(1500, 65));
        var delivered = TestDevice.Random(1600, 66);
        mount.System.DuringEvict = (item.Id, async () =>
        {
            mount.System.DuringEvict = null;
            await mount.Extension.ModifyContentsAsync(item.Id, delivered, item.ContentVersion, Now());
        });
        try
        {
            await Assert.ThrowsAsync<ConcurrentEditException>(() => mount.Adapter.EvictAsync(
                new PlaceholderSpec(name, Drive.Contracts.Nodes.NodeKind.File, 1500, 1), CancellationToken.None));

            await Wait.UntilAsync(
                () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(delivered) == true, "the delivered save on the server");
        }
        finally
        {
            mount.System.DuringEvict = null;
        }
    }

    [Fact]
    public async Task A_child_that_arrives_between_the_empty_check_and_the_removal_of_its_folder_is_not_removed_with_it()
    {
        var folder = await mount.Extension.CreateAsync(WireIds.Root, "race-dir", null);
        var current = (await mount.Extension.StatAsync(folder.Id)).Item ?? throw new InvalidDataException("No folder.");
        Task? arriving = null;
        mount.Adapter.BeforeDeleteRemoval = () =>
        {
            // The engine shows a child of the folder; it either gets in before the check or waits until the removal is done.
            // Another thread: this one holds the catalog, and a call made on it would walk straight in.
            arriving = Task.Run(() => mount.Adapter.MaterializePlaceholderAsync(
                new PlaceholderSpec("race-dir/late.txt", Drive.Contracts.Nodes.NodeKind.File, 700, 1), CancellationToken.None));
            arriving.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default).GetAwaiter().GetResult();
        };
        try
        {
            var reply = await mount.Extension.SendAsync(new WireRequest
            {
                Op = WireOps.Delete, Item = folder.Id, BaseContentVersion = current.ContentVersion, BaseMetaVersion = current.MetaVersion,
            });
            Assert.NotNull(arriving);
            await arriving;

            // Whichever order they happened in, a child the engine placed is in the catalog afterwards.
            var root = await mount.Extension.ListAsync(WireIds.Root);
            var dir = Assert.Single(root, i => i.Name == "race-dir");
            Assert.Contains(await mount.Extension.ListAsync(dir.Id), i => i.Name == "late.txt");
            _ = reply;
        }
        finally
        {
            mount.Adapter.BeforeDeleteRemoval = null;
        }
    }

    [Fact]
    public void The_adapter_does_not_claim_to_report_when_files_were_last_used()
    {
        Assert.False(((IPlatformAdapter)mount.Adapter).ReportsAccess);
    }

    [Fact]
    public async Task Deleting_a_folder_the_engine_has_since_added_a_child_to_is_refused_and_the_child_survives()
    {
        await mount.SeedAsync("keepdir/old.txt", 500, 21);
        await mount.WaitForPlaceholderAsync("keepdir/old.txt");
        var folderId = mount.ItemId("keepdir");

        // The system holds the folder as it is now (with old.txt) when the user removes old.txt and the folder; before the system
        // sends its delete, another device adds late.txt, which the system is told of too late to have shown it.
        var held = (await mount.Extension.StatAsync(folderId)).Item ?? throw new InvalidDataException("No folder.");
        var anchor = await mount.Extension.AnchorAsync();
        await mount.SeedAsync("keepdir/late.txt", 700, 22);
        await Wait.UntilAsync(
            async () => (await mount.Extension.ChangesAsync(anchor)).Items?.Any(i => i.Name == "late.txt") == true, "late.txt in a changes page");

        var (reply, _) = await mount.Extension.SendAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = folderId, Recursive = true, BaseContentVersion = held.ContentVersion, BaseMetaVersion = held.MetaVersion,
        });

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.VersionConflict, reply.Error?.Code);
        Assert.Contains(await mount.Extension.ListAsync(folderId), i => i.Name == "late.txt");
        Assert.NotNull(mount.Server.Find(mount.Mount.Id, "keepdir/late.txt"));
        Assert.NotNull(mount.Server.Find(mount.Mount.Id, "keepdir"));
    }
}
