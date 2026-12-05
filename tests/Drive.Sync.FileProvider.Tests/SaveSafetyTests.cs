using Drive.Sync.Platform;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>
/// A save the system has acknowledged must reach the server whatever order the system's callbacks, the folder poll and
/// the engine's uploads happen in, and an older replay must never replace a newer save.
/// </summary>
public sealed class SaveSafetyTests(MountFixture mount) : IClassFixture<MountFixture>
{
    private ExtensionClient Extension => mount.Extension;

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>A file the user made in the folder, uploaded and clean.</summary>
    private async Task<(Wire.WireItem Item, string Path)> CleanFileAsync(string name, byte[] content)
    {
        await File.WriteAllBytesAsync(mount.System.FullPath(name), content);
        var item = await Extension.CreateAsync(WireIds.Root, name, content);
        await Wait.UntilAsync(() => mount.ServerVersion(name) == 1, $"{name} on the server");
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, name)).Path?.State == "hot", $"{name} clean");
        return (item, name);
    }

    private Task PollUntilAsync(Func<bool> condition, string what) =>
        Wait.UntilAsync(async () =>
        {
            await mount.Adapter.PollNowAsync();
            return condition();
        }, what);

    [Fact]
    public async Task A_save_is_uploaded_even_when_the_folder_still_holds_an_older_copy()
    {
        var (item, name) = await CleanFileAsync("stale-disk.txt", TestDevice.Random(2000, 1));
        var saved = TestDevice.Random(2200, 2);

        // The system's callback carries the new bytes; its folder copy has not caught up.
        await Extension.ModifyContentsAsync(item.Id, saved);

        await Wait.UntilAsync(() => mount.ServerVersion(name) == 2, "the acknowledged save on the server");
        Assert.Equal(saved, mount.Server.ReadFile(mount.Mount.Id, name));
    }

    [Fact]
    public async Task A_save_that_arrives_while_the_previous_one_uploads_is_not_lost_when_that_upload_finishes()
    {
        var (item, name) = await CleanFileAsync("overlap.txt", TestDevice.Random(2000, 3));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.OurDevice && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            await Extension.ModifyContentsAsync(item.Id, TestDevice.Random(2400, 4));
            await Wait.UntilAsync(() => mount.Server.HasDeclaredUpload(mount.Mount.Id, name, mount.OurDevice), "the first save to start uploading");
            var second = TestDevice.Random(2600, 5);

            await Extension.ModifyContentsAsync(item.Id, second);
            gate.TrySetResult();

            await Wait.UntilAsync(
                () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(second) == true, "the newer save to be the server's content");
        }
        finally
        {
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }

    [Fact]
    public async Task A_delayed_replay_of_an_earlier_save_does_not_replace_a_newer_one()
    {
        var (item, name) = await CleanFileAsync("replay.txt", TestDevice.Random(2000, 6));
        var first = TestDevice.Random(2100, 7);
        var second = TestDevice.Random(2300, 8);
        var afterFirst = await Extension.ModifyContentsAsync(item.Id, first, item.ContentVersion);
        var afterSecond = await Extension.ModifyContentsAsync(item.Id, second, afterFirst.ContentVersion);

        var replayed = await Extension.ModifyContentsAsync(item.Id, first, item.ContentVersion);

        Assert.Equal(afterSecond.ContentVersion, replayed.ContentVersion);
        await Wait.UntilAsync(
            () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(second) == true, "the newer save on the server");
        await Task.Delay(500);
        Assert.Equal(second, mount.Server.ReadFile(mount.Mount.Id, name));
    }

    [Fact]
    public async Task A_save_the_poll_saw_first_and_a_later_save_in_the_folder_end_with_the_later_one_on_the_server()
    {
        var (item, name) = await CleanFileAsync("two-saves.txt", TestDevice.Random(2000, 9));
        var first = TestDevice.Random(2100, 10);
        var second = TestDevice.Random(2200, 11);
        await File.WriteAllBytesAsync(mount.System.FullPath(name), first);
        await mount.Adapter.PollNowAsync();
        await File.WriteAllBytesAsync(mount.System.FullPath(name), second);
        File.SetLastWriteTimeUtc(mount.System.FullPath(name), DateTime.UtcNow.AddSeconds(2));

        // Late, the system delivers the first save, taken from the folder before the second one.
        await Extension.ModifyContentsAsync(item.Id, first, item.ContentVersion, Now() - 1);
        await PollUntilAsync(() => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(second) == true, "the second save on the server");
    }

    [Fact]
    public async Task A_delivered_save_and_a_newer_save_in_the_folder_end_with_the_newer_one_on_the_server()
    {
        var (item, name) = await CleanFileAsync("deliver-then-save.txt", TestDevice.Random(2000, 12));
        var first = TestDevice.Random(2100, 13);
        var second = TestDevice.Random(2300, 14);
        await Extension.ModifyContentsAsync(item.Id, first, item.ContentVersion, Now());
        await File.WriteAllBytesAsync(mount.System.FullPath(name), second);
        File.SetLastWriteTimeUtc(mount.System.FullPath(name), DateTime.UtcNow.AddSeconds(3));

        await PollUntilAsync(() => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(second) == true, "the newer save on the server");
    }

    [Fact]
    public async Task A_folder_copy_older_than_the_delivered_save_is_not_taken_for_a_newer_save()
    {
        var (item, name) = await CleanFileAsync("old-disk.txt", TestDevice.Random(2000, 15));
        var saved = TestDevice.Random(2150, 16);
        File.SetLastWriteTimeUtc(mount.System.FullPath(name), DateTime.UtcNow.AddSeconds(-30));
        await Extension.ModifyContentsAsync(item.Id, saved, item.ContentVersion, Now());

        await mount.Adapter.PollNowAsync();
        await mount.Adapter.PollNowAsync();

        await Wait.UntilAsync(() => mount.ServerVersion(name) == 2, "the delivered save on the server");
        Assert.Equal(saved, mount.Server.ReadFile(mount.Mount.Id, name));
    }

    [Fact]
    public async Task A_save_based_on_a_version_the_file_has_moved_past_is_refused_instead_of_uploaded_over_it()
    {
        await mount.SeedAsync("moved-on.txt", 1500, 30);
        await mount.WaitForPlaceholderAsync("moved-on.txt");
        var id = mount.ItemId("moved-on.txt");
        await mount.System.DownloadAsync(id);
        var based = (await Extension.StatAsync(id)).Item?.ContentVersion ?? throw new InvalidDataException("No item.");

        // The other device's newer version arrives and this device lets go of its copy before the late save does.
        var remote = TestDevice.Random(1600, 31);
        await mount.Server.SeedFileAsync(mount.Mount.Id, "moved-on.txt", remote, mount.Other.Id);
        await Wait.UntilAsync(async () => (await Extension.StatAsync(id)).Item?.ContentVersion != based, "the catalog to move to the newer version");

        var (reply, _) = await Extension.SendAsync(
            new WireRequest { Op = WireOps.Modify, Item = id, Fields = [WireFields.Contents], BaseContentVersion = based }, TestDevice.Random(1700, 32));

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.VersionConflict, reply.Error?.Code);
        await Task.Delay(500);
        Assert.Equal(remote, mount.Server.ReadFile(mount.Mount.Id, "moved-on.txt"));
    }

    [Fact]
    public async Task Evicting_a_file_that_was_saved_since_its_last_upload_is_refused_and_keeps_the_save()
    {
        var (item, name) = await CleanFileAsync("saved-late.txt", TestDevice.Random(1200, 33));
        var saved = TestDevice.Random(1250, 34);
        await File.WriteAllBytesAsync(mount.System.FullPath(name), saved);

        await Assert.ThrowsAsync<ConcurrentEditException>(() => mount.Adapter.EvictAsync(
            new Drive.Sync.Platform.PlaceholderSpec(name, Drive.Contracts.Nodes.NodeKind.File, 1200, 1), CancellationToken.None));

        // Only this file's evictions count: other tests on the shared mount evict their own files meanwhile.
        Assert.DoesNotContain(item.Id, mount.System.EvictionsSnapshot());
        Assert.Equal(saved, await File.ReadAllBytesAsync(mount.System.FullPath(name)));
    }

    [Fact]
    public async Task A_delivery_without_a_time_is_not_replaced_by_an_older_folder_copy_the_poll_saw_first()
    {
        var (item, name) = await CleanFileAsync("no-time.txt", TestDevice.Random(2000, 51));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.OurDevice && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            var older = TestDevice.Random(2050, 52);
            var newest = TestDevice.Random(2090, 53);
            await File.WriteAllBytesAsync(mount.System.FullPath(name), older);
            await mount.Adapter.PollNowAsync();
            await Extension.ModifyContentsAsync(item.Id, older, item.ContentVersion);
            await Extension.ModifyContentsAsync(item.Id, newest);

            // The folder still holds the older save; looking at it must not undo the newest one.
            await mount.Adapter.PollNowAsync();
            await mount.Adapter.PollNowAsync();
            gate.TrySetResult();

            await Wait.UntilAsync(
                () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(newest) == true, "the newest save on the server");
        }
        finally
        {
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }

    [Fact]
    public async Task Marking_clean_for_content_that_is_no_longer_current_changes_nothing_and_says_so()
    {
        var first = TestDevice.Random(2000, 71);
        var (item, name) = await CleanFileAsync("window.txt", first);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.OurDevice && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            // Upload A completes while save B has just landed: B is the current content, A is what was committed.
            var saved = TestDevice.Random(2100, 72);
            await Extension.ModifyContentsAsync(item.Id, saved, item.ContentVersion, Now());

            var applied = await mount.Adapter.MarkCleanAsync(name, Drive.Contracts.ContentHash.Compute(first), Drive.Contracts.ContentHash.Compute(first).Hex, CancellationToken.None);

            Assert.False(applied);
            var state = await mount.Adapter.GetStateAsync(name, CancellationToken.None);
            Assert.True(state.IsDirty);
            await using (var stream = await mount.Adapter.OpenReadAsync(name, CancellationToken.None))
            {
                using var read = new MemoryStream();
                await stream.CopyToAsync(read);
                Assert.Equal(saved, read.ToArray());
            }

            Assert.True(await mount.Adapter.MarkCleanAsync(name, Drive.Contracts.ContentHash.Compute(saved), Drive.Contracts.ContentHash.Compute(saved).Hex, CancellationToken.None));
            Assert.False((await mount.Adapter.GetStateAsync(name, CancellationToken.None)).IsDirty);
        }
        finally
        {
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }

    [Fact]
    public async Task A_delete_based_on_an_older_version_does_not_remove_a_newer_pending_save()
    {
        var (item, name) = await CleanFileAsync("stale-delete.txt", TestDevice.Random(2000, 73));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.OurDevice && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            var saved = TestDevice.Random(2100, 74);
            await Extension.ModifyContentsAsync(item.Id, saved, item.ContentVersion, Now());

            var (stale, _) = await Extension.SendAsync(new WireRequest
            {
                Op = WireOps.Delete, Item = item.Id, BaseContentVersion = item.ContentVersion, BaseMetaVersion = item.MetaVersion,
            });

            Assert.False(stale.Ok);
            Assert.Equal(WireErrorCodes.VersionConflict, stale.Error?.Code);
            Assert.NotNull((await Extension.StatAsync(item.Id)).Item);
            gate.TrySetResult();
            await Wait.UntilAsync(
                () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(saved) == true, "the newer save to reach the server");
        }
        finally
        {
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }

    [Fact]
    public async Task A_non_recursive_delete_of_a_folder_that_gained_a_child_deletes_nothing()
    {
        await mount.SeedAsync("shared/old.txt", 800, 90);
        await mount.WaitForPlaceholderAsync("shared/old.txt");
        var folderId = mount.ItemId("shared");

        // The other device adds a file the system has not been told about; the system deletes the folder it thinks is
        // empty, without the recursive option.
        await mount.SeedAsync("shared/new.docx", 900, 91);
        await mount.WaitForPlaceholderAsync("shared/new.docx");
        var folder = (await Extension.StatAsync(folderId)).Item ?? throw new InvalidDataException("No folder.");

        var (refused, _) = await Extension.SendAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = folderId, BaseContentVersion = folder.ContentVersion, BaseMetaVersion = folder.MetaVersion,
        });

        Assert.False(refused.Ok);
        Assert.Equal(WireErrorCodes.NotEmpty, refused.Error?.Code);
        Assert.NotNull((await Extension.StatAsync(mount.ItemId("shared/new.docx"))).Item);
        Assert.NotNull(mount.Server.Find(mount.Mount.Id, "shared/new.docx"));
    }

    [Fact]
    public async Task A_recursive_delete_of_a_folder_removes_it_and_its_children()
    {
        var folder = await Extension.CreateAsync(WireIds.Root, "gone", null);
        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "gone") is not null, "the folder on the server");
        Directory.CreateDirectory(mount.System.FullPath("gone"));
        var content = TestDevice.Random(800, 92);
        await File.WriteAllBytesAsync(mount.System.FullPath("gone/a.txt"), content);
        await Extension.CreateAsync(folder.Id, "a.txt", content);
        await Wait.UntilAsync(() => mount.ServerVersion("gone/a.txt") == 1, "the child on the server");
        var current = (await Extension.StatAsync(folder.Id)).Item ?? throw new InvalidDataException("No folder.");

        await Extension.OkAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = folder.Id, Recursive = true, BaseContentVersion = current.ContentVersion, BaseMetaVersion = current.MetaVersion,
        });

        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "gone") is null, "the folder gone from the server");
    }

    [Fact]
    public async Task A_delete_based_on_an_older_server_version_is_a_conflict_not_a_delete()
    {
        await mount.SeedAsync("seven.txt", 1200, 93);
        await mount.WaitForPlaceholderAsync("seven.txt");
        var id = mount.ItemId("seven.txt");
        var seen = (await Extension.StatAsync(id)).Item ?? throw new InvalidDataException("No item.");

        // Version 7 arrives while the system still shows the version it was listed with.
        await mount.Server.SeedFileAsync(mount.Mount.Id, "seven.txt", TestDevice.Random(1300, 94), mount.Other.Id);
        await Wait.UntilAsync(async () => (await Extension.StatAsync(id)).Item?.ContentVersion != seen.ContentVersion, "the catalog to move on");

        var (refused, _) = await Extension.SendAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = id, BaseContentVersion = seen.ContentVersion, BaseMetaVersion = seen.MetaVersion,
        });

        Assert.False(refused.Ok);
        Assert.Equal(WireErrorCodes.VersionConflict, refused.Error?.Code);
        Assert.NotNull(mount.Server.Find(mount.Mount.Id, "seven.txt"));
    }

    [Fact]
    public async Task A_delete_that_knows_the_current_version_goes_through()
    {
        var (item, name) = await CleanFileAsync("current-delete.txt", TestDevice.Random(1500, 75));
        var current = (await Extension.StatAsync(item.Id)).Item ?? throw new InvalidDataException("No item.");

        await Extension.OkAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = item.Id, BaseContentVersion = current.ContentVersion, BaseMetaVersion = current.MetaVersion,
        });

        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, name) is null, "the file gone from the server");
    }

    [Fact]
    public async Task A_rename_that_arrives_with_a_stale_content_update_changes_neither()
    {
        await mount.SeedAsync("both.txt", 1500, 80);
        await mount.WaitForPlaceholderAsync("both.txt");
        var id = mount.ItemId("both.txt");
        await mount.System.DownloadAsync(id);
        var based = (await Extension.StatAsync(id)).Item?.ContentVersion ?? throw new InvalidDataException("No item.");
        var remote = TestDevice.Random(1600, 81);
        await mount.Server.SeedFileAsync(mount.Mount.Id, "both.txt", remote, mount.Other.Id);
        await Wait.UntilAsync(async () => (await Extension.StatAsync(id)).Item?.ContentVersion != based, "the catalog to move to the newer version");

        var (reply, _) = await Extension.SendAsync(
            new WireRequest
            {
                Op = WireOps.Modify, Item = id, Fields = [WireFields.Name, WireFields.Contents], Name = "both-renamed.txt", BaseContentVersion = based,
            },
            TestDevice.Random(1700, 82));

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.VersionConflict, reply.Error?.Code);
        Assert.Equal("both.txt", (await Extension.StatAsync(id)).Item?.Name);
    }

    [Fact]
    public async Task Marking_clean_keeps_a_newer_pending_save()
    {
        var (item, name) = await CleanFileAsync("keep-pending.txt", TestDevice.Random(2000, 17));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.OurDevice && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            await File.WriteAllBytesAsync(mount.System.FullPath(name), TestDevice.Random(2050, 18));
            await Extension.ModifyContentsAsync(item.Id, TestDevice.Random(2050, 18), item.ContentVersion, Now());
            await Wait.UntilAsync(() => mount.Server.HasDeclaredUpload(mount.Mount.Id, name, mount.OurDevice), "the upload to start");
            var newest = TestDevice.Random(2090, 19);
            await Extension.ModifyContentsAsync(item.Id, newest);
            gate.TrySetResult();

            await Wait.UntilAsync(
                () => mount.Server.ReadFile(mount.Mount.Id, name)?.AsSpan().SequenceEqual(newest) == true, "the newest save on the server");
        }
        finally
        {
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }
}
