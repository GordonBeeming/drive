using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

public sealed class AdapterTests(MountFixture mount) : IClassFixture<MountFixture>
{
    private ExtensionClient Extension => mount.Extension;

    /// <summary>The user saves a new file in the domain folder; the system then reports it to the extension.</summary>
    private async Task<WireItem> UserCreatesAsync(string parentId, string parentPath, string name, byte[] content)
    {
        var path = parentPath.Length == 0 ? name : parentPath + "/" + name;
        Directory.CreateDirectory(Path.GetDirectoryName(mount.System.FullPath(path)) ?? string.Empty);
        await File.WriteAllBytesAsync(mount.System.FullPath(path), content);
        return await Extension.CreateAsync(parentId, name, content);
    }

    [Fact]
    public async Task Folder_pull_repairs_a_local_save_dropped_by_the_system()
    {
        const string path = "active/report.txt";
        await mount.SeedAsync("active/marker.txt");
        await mount.WaitForPlaceholderAsync("active/marker.txt");
        var folder = (await Extension.ListAsync(WireIds.Root)).Single(i => i.Name == "active");
        var content = TestDevice.Random(2048, 8);
        var item = await UserCreatesAsync(folder.Id, "active", "report.txt", content);
        await Wait.UntilAsync(async () => mount.ServerVersion(path) == 1
            && (await Extension.StatAsync(item.Id)).Item?.Uploaded is null, "the local save to commit");

        Assert.True((await Extension.StatAsync(item.Id)).Item?.KeepDownloaded);
        mount.System.MarkDataless(path);
        var pull = await mount.Ours.PullAsync(null, Path.Combine(mount.LinkPath, "active"), true, CancellationToken.None);
        Assert.Equal(0, pull.AlreadyLocal);
        await Wait.UntilAsync(() => !mount.System.IsDataless(path), "the local save to come back");
        Assert.Equal(content, await File.ReadAllBytesAsync(mount.System.FullPath(path)));
    }

    [Fact]
    public async Task A_file_made_on_another_device_lists_as_a_placeholder_with_its_size_and_version()
    {
        await mount.SeedAsync("notes/a.txt", 1234);
        await mount.WaitForPlaceholderAsync("notes/a.txt");

        var root = await Extension.ListAsync(WireIds.Root);
        var folder = Assert.Single(root, i => i.Name == "notes");
        var file = Assert.Single(await Extension.ListAsync(folder.Id));

        Assert.Null(file.KeepDownloaded);
        Assert.Null(folder.KeepDownloaded);
        Assert.Equal("a.txt", file.Name);
        Assert.Equal(WireKinds.File, file.Kind);
        Assert.Equal(1234UL, file.Size);
        Assert.Equal("s1", file.ContentVersion);
        Assert.Equal(folder.Id, file.Parent);
        Assert.Equal(file.Id, (await Extension.StatAsync(file.Id)).Item?.Id);
        Assert.Equal(Guid.Parse(file.Id), Guid.Parse(file.Id));
    }

    [Fact]
    public async Task Items_are_identified_by_the_engines_node_ids()
    {
        await mount.SeedAsync("ids.txt");
        await mount.WaitForPlaceholderAsync("ids.txt");

        var item = (await Extension.ListAsync(WireIds.Root)).Single(i => i.Name == "ids.txt");

        Assert.Equal(mount.Server.Find(mount.Mount.Id, "ids.txt")?.Id.ToString(), item.Id);
    }

    [Fact]
    public async Task Fetching_a_placeholder_hydrates_it_and_returns_the_bytes()
    {
        var content = await mount.SeedAsync("open.bin", 50_000, 7);
        await mount.WaitForPlaceholderAsync("open.bin");
        var id = mount.ItemId("open.bin");

        var (reply, payload) = await Extension.SendAsync(new WireRequest { Op = WireOps.Fetch, Item = id });

        Assert.True(reply.Ok, reply.Error?.Message);
        Assert.Equal(content, payload);
        Assert.Equal((ulong)content.Length, reply.Payload);
        Assert.Equal(mount.OurDevice, mount.Server.LeaseHolder(mount.Mount.Id, "open.bin"));
    }

    [Fact]
    public async Task Opening_a_placeholder_the_engine_has_not_stored_yet_waits_for_it_instead_of_failing()
    {
        // The placeholder is visible to the extension before the engine's own record of the node exists.
        await mount.Adapter.MaterializePlaceholderAsync(
            new Drive.Sync.Platform.PlaceholderSpec("early.txt", Drive.Contracts.Nodes.NodeKind.File, 700, 1), CancellationToken.None);
        var id = (await Extension.ListAsync(WireIds.Root)).Single(i => i.Name == "early.txt").Id;
        var content = TestDevice.Random(700, 61);

        var opening = Extension.SendAsync(new WireRequest { Op = WireOps.Fetch, Item = id });
        await Task.Delay(300);
        await mount.Server.SeedFileAsync(mount.Mount.Id, "early.txt", content);
        var (reply, payload) = await opening;

        Assert.True(reply.Ok, reply.Error?.Message);
        Assert.Equal(content, payload);
    }

    [Fact]
    public async Task Opening_one_file_in_a_project_downloads_the_rest_through_the_system()
    {
        await mount.SeedAsync("proj/.git/HEAD", 40);
        await mount.SeedAsync("proj/src/a.cs", 900, 2);
        await mount.SeedAsync("proj/src/b.cs", 900, 3);
        await mount.WaitForPlaceholderAsync("proj/src/b.cs");
        await mount.WaitForPlaceholderAsync("proj/.git/HEAD");

        await Extension.OkAsync(new WireRequest { Op = WireOps.Fetch, Item = mount.ItemId("proj/src/a.cs") });

        await Wait.UntilAsync(
            () => mount.System.Downloads.Contains(mount.ItemId("proj/src/b.cs")) && mount.System.Downloads.Contains(mount.ItemId("proj/.git/HEAD")),
            "the system to be asked to download the rest of the project");
        await Wait.UntilAsync(
            () => !mount.System.IsDataless("proj/src/b.cs") && !mount.System.IsDataless("proj/.git/HEAD"), "the rest of the project on disk");
    }

    [Fact]
    public async Task A_download_the_system_could_not_do_yet_is_asked_for_again()
    {
        await mount.SeedAsync("retry/.git/HEAD", 40);
        await mount.SeedAsync("retry/one.txt", 900, 2);
        await mount.SeedAsync("retry/two.txt", 900, 3);
        await mount.WaitForPlaceholderAsync("retry/two.txt");
        await mount.WaitForPlaceholderAsync("retry/.git/HEAD");
        mount.System.FailNextDownloads = 2;

        await Extension.OkAsync(new WireRequest { Op = WireOps.Fetch, Item = mount.ItemId("retry/one.txt") });

        await Wait.UntilAsync(
            () => !mount.System.IsDataless("retry/two.txt") && !mount.System.IsDataless("retry/.git/HEAD"), "the rest of the project after a retry");
    }

    [Fact]
    public async Task A_file_with_an_upload_pending_elsewhere_fails_to_open_with_a_clear_error()
    {
        await mount.SeedAsync("busy.bin", 3 * 1024 * 1024, 4);
        await mount.WaitForPlaceholderAsync("busy.bin");
        await mount.Other.PullAsync("busy.bin");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.Server.Hook = async (device, call, ct) =>
        {
            if (device == mount.Other.Id && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };

        try
        {
            // An upload of this device's own declares an intent too; waiting for any declared intent would take it for the other device's.
            await UserCreatesAsync(WireIds.Root, string.Empty, "noise-before-busy.txt", TestDevice.Random(5000, 90));
            mount.Other.Write("busy.bin", TestDevice.Random(3 * 1024 * 1024, 5));
            await Wait.UntilAsync(
                () => mount.Server.HasDeclaredUpload(mount.Mount.Id, "busy.bin", mount.Other.Id), "the other device to declare its upload of busy.bin");

            var (reply, _) = await Extension.SendAsync(new WireRequest { Op = WireOps.Fetch, Item = mount.ItemId("busy.bin") });

            Assert.False(reply.Ok);
            Assert.Equal(WireErrorCodes.PendingUpload, reply.Error?.Code);
            Assert.Contains("busy.bin", reply.Error?.Message, StringComparison.Ordinal);
        }
        finally
        {
            gate.TrySetResult();
            mount.Server.Hook = null;
        }
    }

    [Fact]
    public async Task A_created_file_is_uploaded_and_a_replayed_create_does_not_upload_it_again()
    {
        var content = TestDevice.Random(20_000, 8);

        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "made.txt", content);
        await Wait.UntilAsync(() => mount.ServerVersion("made.txt") == 1, "made.txt on the server");
        var again = await Extension.CreateAsync(WireIds.Root, "made.txt", content, mayExist: true);

        Assert.Equal(item.Id, again.Id);
        Assert.Equal(content, mount.Server.ReadFile(mount.Mount.Id, "made.txt"));
        await Task.Delay(500);
        Assert.Equal(1, mount.ServerVersion("made.txt"));
    }

    [Fact]
    public async Task A_new_file_in_the_folder_is_found_and_uploaded_before_the_system_reports_it()
    {
        var content = TestDevice.Random(6000, 11);
        await File.WriteAllBytesAsync(mount.System.FullPath("found.txt"), content);

        await PollUntilAsync(() => mount.ServerVersion("found.txt") == 1, "found.txt on the server");

        Assert.Equal(content, mount.Server.ReadFile(mount.Mount.Id, "found.txt"));
    }

    [Fact]
    public async Task The_systems_later_report_of_a_found_file_adopts_it_instead_of_making_a_second_one()
    {
        var content = TestDevice.Random(6000, 12);
        await File.WriteAllBytesAsync(mount.System.FullPath("adopt.txt"), content);
        await PollUntilAsync(() => mount.ServerVersion("adopt.txt") == 1, "adopt.txt on the server");
        var found = (await Extension.ListAsync(WireIds.Root)).Single(i => i.Name == "adopt.txt");

        var reported = await Extension.CreateAsync(WireIds.Root, "adopt.txt", content);
        await Task.Delay(500);

        Assert.Equal(found.Id, reported.Id);
        Assert.Equal(1, mount.ServerVersion("adopt.txt"));
        Assert.Single(await Extension.ListAsync(WireIds.Root), i => i.Name == "adopt.txt");
    }

    [Fact]
    public async Task A_found_file_the_system_reports_with_different_content_is_uploaded_again()
    {
        await File.WriteAllBytesAsync(mount.System.FullPath("differs.txt"), TestDevice.Random(2000, 1));
        await PollUntilAsync(() => mount.ServerVersion("differs.txt") == 1, "differs.txt on the server");
        var later = TestDevice.Random(2500, 2);
        await File.WriteAllBytesAsync(mount.System.FullPath("differs.txt"), later);

        await Extension.CreateAsync(WireIds.Root, "differs.txt", later);

        await PollUntilAsync(() => mount.ServerVersion("differs.txt") == 2, "the newer content on the server");
        Assert.Equal(later, mount.Server.ReadFile(mount.Mount.Id, "differs.txt"));
    }

    [Fact]
    public async Task A_temporary_file_that_vanishes_before_it_settles_is_never_registered()
    {
        await File.WriteAllBytesAsync(mount.System.FullPath("scratch.tmp"), [1, 2, 3]);
        await mount.Adapter.PollNowAsync();
        File.Delete(mount.System.FullPath("scratch.tmp"));
        await Task.Delay(100);
        await mount.Adapter.PollNowAsync();
        await mount.Adapter.PollNowAsync();

        Assert.DoesNotContain(await Extension.ListAsync(WireIds.Root), i => i.Name == "scratch.tmp");
        Assert.Equal(0, mount.ServerVersion("scratch.tmp"));
    }

    [Fact]
    public async Task A_registered_file_that_disappears_before_the_system_reports_it_is_forgotten()
    {
        await File.WriteAllBytesAsync(mount.System.FullPath("short.txt"), TestDevice.Random(1000, 5));
        await PollUntilAsync(() => mount.ServerVersion("short.txt") == 1, "short.txt on the server");

        File.Delete(mount.System.FullPath("short.txt"));

        await PollUntilAsync(() => mount.Server.Find(mount.Mount.Id, "short.txt") is null, "short.txt gone from the server");
        Assert.DoesNotContain(await Extension.ListAsync(WireIds.Root), i => i.Name == "short.txt");
    }

    [Fact]
    public async Task Found_items_are_not_announced_to_the_system_which_will_report_them_itself()
    {
        var anchor = await Extension.AnchorAsync();
        await File.WriteAllBytesAsync(mount.System.FullPath("quiet.txt"), [7]);
        await PollUntilAsync(() => mount.ServerVersion("quiet.txt") == 1, "quiet.txt on the server");

        var changes = await Extension.ChangesAsync(anchor);

        Assert.DoesNotContain(changes.Items ?? [], i => i.Name == "quiet.txt");
    }

    private async Task PollUntilAsync(Func<bool> condition, string what) =>
        await Wait.UntilAsync(async () =>
        {
            await mount.Adapter.PollNowAsync();
            return condition();
        }, what);

    [Fact]
    public async Task Creating_over_an_existing_name_without_may_exist_is_refused()
    {
        await Extension.CreateAsync(WireIds.Root, "dup.txt", [1, 2, 3]);

        var (reply, _) = await Extension.SendAsync(
            new WireRequest { Op = WireOps.Create, Parent = WireIds.Root, Name = "dup.txt", Kind = WireKinds.File }, [4]);

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.Exists, reply.Error?.Code);
    }

    [Fact]
    public async Task A_created_folder_with_a_file_in_it_reaches_the_server()
    {
        var folder = await Extension.CreateAsync(WireIds.Root, "made-dir", null);
        await Extension.CreateAsync(folder.Id, "inside.txt", [9, 9, 9]);

        await Wait.UntilAsync(() => mount.ServerVersion("made-dir/inside.txt") == 1, "the file in the new folder on the server");
    }

    [Fact]
    public async Task An_edit_reported_by_the_system_is_uploaded_once_even_when_the_watcher_saw_it_first()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "edit.txt", TestDevice.Random(5000, 1));
        await Wait.UntilAsync(() => mount.ServerVersion("edit.txt") == 1, "edit.txt on the server");
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "edit.txt")).Path?.State == "hot", "edit.txt to be clean");
        var edited = TestDevice.Random(5000, 2);

        // The user saves in the system's folder; the daemon's own look at the folder finds it before the system reports it.
        File.WriteAllBytes(mount.System.FullPath("edit.txt"), edited);
        await mount.Adapter.PollNowAsync();
        await Wait.UntilAsync(() => mount.ServerVersion("edit.txt") == 2, "the edit on the server");

        var reply = await Extension.ModifyContentsAsync(item.Id, edited);
        await Task.Delay(700);

        Assert.Equal(edited, mount.Server.ReadFile(mount.Mount.Id, "edit.txt"));

        // The file's own version says whether it was committed again; the server's commit count is shared with every
        // other test on this mount and moves with their leftover uploads.
        Assert.Equal(2, mount.ServerVersion("edit.txt"));
        Assert.Equal(item.Id, reply.Id);
    }

    [Fact]
    public async Task An_item_is_not_uploaded_until_its_save_is_on_the_server_and_the_system_is_told_when_it_is()
    {
        var created = await UserCreatesAsync(WireIds.Root, string.Empty, "evictable.txt", TestDevice.Random(2000, 4));
        Assert.False(created.Uploaded ?? true);
        var anchor = await Extension.AnchorAsync();

        await Wait.UntilAsync(() => mount.ServerVersion("evictable.txt") == 1, "evictable.txt on the server");
        await Wait.UntilAsync(async () => (await Extension.StatAsync(created.Id)).Item?.Uploaded is null, "the item to count as uploaded");

        // The flag changed after the system last saw the item, so the change feed carries it.
        var changes = await Extension.ChangesAsync(anchor);
        Assert.Contains(changes.Items ?? [], i => i.Id == created.Id && i.Uploaded is null);
    }

    [Fact]
    public async Task The_system_saying_a_file_was_used_is_accepted_without_changing_it()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "used.txt", TestDevice.Random(1000, 5));
        await Wait.UntilAsync(() => mount.ServerVersion("used.txt") == 1, "used.txt on the server");
        var before = (await Extension.StatAsync(item.Id)).Item ?? throw new InvalidDataException("No item.");

        var reply = await Extension.OkAsync(new WireRequest
        {
            Op = WireOps.Modify, Item = item.Id, Fields = [WireFields.LastUsed], LastUsed = 1.0, BaseContentVersion = before.ContentVersion, BaseMetaVersion = before.MetaVersion,
        });

        Assert.Equal(before.ContentVersion, reply.Item?.ContentVersion);
        Assert.Equal(1, mount.ServerVersion("used.txt"));
    }

    [Fact]
    public async Task A_modification_request_the_system_could_not_take_is_asked_again()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "retry.txt", TestDevice.Random(2000, 1));
        await Wait.UntilAsync(() => mount.ServerVersion("retry.txt") == 1, "retry.txt on the server");
        mount.System.FailModificationFor.Add(item.Id);

        File.WriteAllBytes(mount.System.FullPath("retry.txt"), TestDevice.Random(2000, 2));
        await mount.Adapter.PollNowAsync();

        await Wait.UntilAsync(
            () => mount.System.ModificationRequests.Count(id => id == item.Id) >= 2, "the second request for the same item");
    }

    [Fact]
    public async Task A_new_file_created_without_content_is_refused_instead_of_made_empty()
    {
        var (reply, _) = await Extension.SendAsync(new WireRequest
        {
            Op = WireOps.Create, Parent = WireIds.Root, Name = "nothing.txt", Kind = WireKinds.File, HasContents = false,
        });

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.Invalid, reply.Error?.Code);
        Assert.DoesNotContain(await Extension.ListAsync(WireIds.Root), i => i.Name == "nothing.txt");
    }

    [Fact]
    public async Task An_edit_reported_only_by_the_system_is_uploaded()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "sys.txt", TestDevice.Random(3000, 1));
        await Wait.UntilAsync(() => mount.ServerVersion("sys.txt") == 1, "sys.txt on the server");
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "sys.txt")).Path?.State == "hot", "sys.txt to be clean");
        var edited = TestDevice.Random(3500, 2);

        // The system hands the extension the content of the file the user just saved in its folder.
        File.WriteAllBytes(mount.System.FullPath("sys.txt"), edited);
        await Extension.ModifyContentsAsync(item.Id, edited);

        await Wait.UntilAsync(() => mount.ServerVersion("sys.txt") == 2, "the edit on the server");
        Assert.Equal(edited, mount.Server.ReadFile(mount.Mount.Id, "sys.txt"));
    }

    [Fact]
    public async Task Deleting_through_the_extension_deletes_on_the_server()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "gone.txt", [1]);
        await Wait.UntilAsync(() => mount.ServerVersion("gone.txt") == 1, "gone.txt on the server");

        await Extension.DeleteAsync(item.Id);

        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "gone.txt") is null, "gone.txt removed from the server");
        var (reply, _) = await Extension.SendAsync(new WireRequest { Op = WireOps.Stat, Item = item.Id });
        Assert.Equal(WireErrorCodes.NotFound, reply.Error?.Code);
    }

    [Fact]
    public async Task Renaming_through_the_extension_renames_on_the_server()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "before.txt", [1, 2]);
        await Wait.UntilAsync(() => mount.ServerVersion("before.txt") == 1, "before.txt on the server");
        var folder = await Extension.CreateAsync(WireIds.Root, "moved-to", null);
        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "moved-to") is not null, "moved-to on the server");

        var reply = await Extension.OkAsync(new WireRequest
        {
            Op = WireOps.Modify, Item = item.Id, Fields = [WireFields.Name, WireFields.Parent], Name = "after.txt", Parent = folder.Id,
        });

        Assert.Equal("after.txt", reply.Item?.Name);
        Assert.Equal(folder.Id, reply.Item?.Parent);
        await Wait.UntilAsync(() => mount.ServerVersion("moved-to/after.txt") == 1, "the renamed file on the server");
        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "before.txt") is null, "before.txt gone from the server");
        Assert.Equal([1, 2], mount.Server.ReadFile(mount.Mount.Id, "moved-to/after.txt"));
    }

    [Fact]
    public async Task A_rename_the_system_reports_after_the_poll_found_the_new_name_still_succeeds()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "old-name.txt", [1, 2, 3]);
        await Wait.UntilAsync(() => mount.ServerVersion("old-name.txt") == 1, "old-name.txt on the server");
        File.Move(mount.System.FullPath("old-name.txt"), mount.System.FullPath("new-name.txt"));
        await PollUntilAsync(() => mount.Server.Find(mount.Mount.Id, "new-name.txt")?.Version is not null, "the poll to find new-name.txt");

        var reply = await Extension.OkAsync(new WireRequest { Op = WireOps.Modify, Item = item.Id, Fields = [WireFields.Name], Name = "new-name.txt" });

        Assert.Equal(item.Id, reply.Item?.Id);
        Assert.Equal("new-name.txt", reply.Item?.Name);
        Assert.Single(await Extension.ListAsync(WireIds.Root), i => i.Name == "new-name.txt");
        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "old-name.txt") is null, "old-name.txt gone from the server");
        Assert.Equal([1, 2, 3], mount.Server.ReadFile(mount.Mount.Id, "new-name.txt"));
    }

    /// <summary>A payload that, the first time it is read, lets the folder poll find the file: the system's create and the poll meet.</summary>
    private sealed class MeetingPayload(byte[] content, Func<Task> meet) : Stream
    {
        private readonly MemoryStream _inner = new(content);
        private bool _met;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => content.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_met)
            {
                _met = true;
                await meet().ConfigureAwait(false);
            }

            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_create_the_poll_found_the_same_file_for_while_the_bytes_arrived_adopts_the_found_item()
    {
        var content = TestDevice.Random(1800, 41);
        await File.WriteAllBytesAsync(mount.System.FullPath("meet.txt"), content);
        var payload = new MeetingPayload(content, () => Wait.UntilAsync(async () =>
        {
            await mount.Adapter.PollNowAsync();
            return (await Extension.ListAsync(WireIds.Root)).Any(i => i.Name == "meet.txt");
        }, "the poll to register meet.txt while the bytes are still arriving"));

        var reply = await mount.Adapter.HandleAsync(
            new WireRequest { Op = WireOps.Create, Parent = WireIds.Root, Name = "meet.txt", Kind = WireKinds.File, Payload = (ulong)content.Length },
            payload,
            CancellationToken.None);

        reply.Finished?.Invoke();
        Assert.True(reply.Header.Ok, reply.Header.Error?.Message);
        Assert.StartsWith("w", reply.Header.Item?.Id, StringComparison.Ordinal);
        Assert.Single(await Extension.ListAsync(WireIds.Root), i => i.Name == "meet.txt");
        await Wait.UntilAsync(() => mount.ServerVersion("meet.txt") == 1, "meet.txt on the server");
        Assert.Equal(content, mount.Server.ReadFile(mount.Mount.Id, "meet.txt"));
    }

    [Fact]
    public async Task The_changes_feed_reports_remote_creates_renames_and_deletes_after_an_anchor()
    {
        var anchor = await Extension.AnchorAsync();

        await mount.SeedAsync("feed/one.txt", 100);
        await Wait.UntilAsync(async () => (await Extension.ChangesAsync(anchor)).Items?.Any(i => i.Name == "one.txt") == true, "the new file in the feed");
        var changes = await Extension.ChangesAsync(anchor);
        var one = Assert.Single(changes.Items ?? [], i => i.Name == "one.txt");

        Assert.NotEqual(anchor, changes.Anchor);
        Assert.Contains(changes.Items ?? [], i => i.Name == "feed");
        var next = changes.Anchor ?? throw new InvalidDataException("No anchor.");

        // Another client deletes the file on the server; the feed has to carry the removal.
        var node = mount.Server.Find(mount.Mount.Id, "feed/one.txt") ?? throw new InvalidOperationException("The server lost the file.");
        await mount.Server.CreateClient(Drive.Contracts.DeviceId.New()).DeleteSeeingEverythingAsync(node.Id);
        await Wait.UntilAsync(async () => (await Extension.ChangesAsync(next)).Deleted?.Contains(one.Id) == true, "the deletion in the feed");
    }

    [Fact]
    public async Task A_large_change_set_arrives_in_pages_with_more_coming()
    {
        var anchor = await Extension.AnchorAsync();
        for (var i = 0; i < 8; i++)
        {
            await mount.SeedAsync($"page/pg{i}.txt", 10, i);
        }

        await Wait.UntilAsync(async () =>
        {
            var all = new List<string>();
            var since = anchor;
            var pages = 0;
            while (true)
            {
                var reply = await Extension.ChangesAsync(since);
                all.AddRange((reply.Items ?? []).Select(i => i.Name));
                since = reply.Anchor ?? throw new InvalidDataException("No anchor.");
                pages++;
                if (reply.More != true)
                {
                    return all.Count(n => n.StartsWith("pg", StringComparison.Ordinal)) == 8 && pages > 1;
                }
            }
        }, "eight files in more than one page");
    }

    [Fact]
    public async Task An_anchor_the_daemon_does_not_know_is_refused_so_the_system_starts_over()
    {
        var (reply, _) = await Extension.SendAsync(new WireRequest { Op = WireOps.Changes, Since = "someone-elses.99" });

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.Invalid, reply.Error?.Code);
    }

    [Theory]
    [InlineData("busy", 2, false)]
    [InlineData("retry", 2, true)]
    [InlineData("late", 1, true)]
    public async Task Eviction_rechecks_local_availability_and_restores_retention_on_refusal(string mode, int attempts, bool evicted)
    {
        var name = $"release-{mode}.txt";
        await mount.SeedAsync(name);
        await mount.WaitForPlaceholderAsync(name);
        var id = mount.ItemId(name);
        await mount.System.DownloadAsync(id);
        var anchor = await Extension.AnchorAsync();
        var released = false;
        var calls = 0;
        mount.System.EvictFailure = item =>
        {
            if (item != id)
            {
                return null;
            }

            calls++;
            if (mode == "late")
            {
                mount.System.MarkDataless(name);
            }

            return mode == "retry" && Volatile.Read(ref released) ? null : "busy";
        };

        try
        {
            var eviction = mount.Ours.EvictAsync(null, Path.Combine(mount.LinkPath, name), CancellationToken.None);
            if (mode != "late")
            {
                await Wait.UntilAsync(() => Volatile.Read(ref calls) > 0, "first refusal");
                await Task.Delay(100);
                var page = await Extension.ChangesAsync(anchor, workingSet: true);
                Assert.Contains(page.Items ?? [], i => i.Id == id && i.KeepDownloaded is null);
                Volatile.Write(ref released, true);
            }

            if (evicted)
            {
                Assert.Equal(1, (await eviction).Evicted);
            }
            else
            {
                await Assert.ThrowsAsync<Drive.Sync.Engine.SyncRequestException>(() => eviction);
            }

            Assert.Equal(attempts, calls);
            Assert.Equal(evicted, mount.System.IsDataless(name));
            Assert.Equal(!evicted, (await Extension.StatAsync(id)).Item?.KeepDownloaded == true);
        }
        finally
        {
            mount.System.EvictFailure = null;
        }
    }

    [Fact]
    public async Task Evicting_asks_the_system_to_drop_the_content_and_keeps_the_item()
    {
        await mount.SeedAsync("cold.txt", 700, 3);
        await mount.WaitForPlaceholderAsync("cold.txt");
        await mount.System.DownloadAsync(mount.ItemId("cold.txt"));
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "cold.txt")).Path?.State == "hot", "cold.txt to be hot");

        Assert.True((await Extension.StatAsync(mount.ItemId("cold.txt"))).Item?.KeepDownloaded);
        var result = await mount.Ours.EvictAsync(null, Path.Combine(mount.LinkPath, "cold.txt"), CancellationToken.None);

        Assert.Equal(1, result.Evicted);
        Assert.Contains(mount.ItemId("cold.txt"), mount.System.Evictions);
        Assert.True(mount.System.IsDataless("cold.txt"));
        Assert.Null((await Extension.StatAsync(mount.ItemId("cold.txt"))).Item?.KeepDownloaded);
        Assert.Equal(700UL, (await Extension.StatAsync(mount.ItemId("cold.txt"))).Item?.Size);
    }

    [Fact]
    public async Task A_folder_poll_that_lands_while_the_system_takes_the_bytes_does_not_stop_the_eviction()
    {
        await mount.SeedAsync("midway.txt", 700, 4);
        await mount.WaitForPlaceholderAsync("midway.txt");
        await mount.System.DownloadAsync(mount.ItemId("midway.txt"));
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "midway.txt")).Path?.State == "hot", "midway.txt to be hot");

        // The poll sees the file emptied but still holding content, as a system that evicts in two steps would show it.
        mount.System.BetweenEvictSteps = (mount.ItemId("midway.txt"), () => mount.Adapter.PollNowAsync());
        Drive.Sync.Control.EvictResult result;
        try
        {
            result = await mount.Ours.EvictAsync(null, Path.Combine(mount.LinkPath, "midway.txt"), CancellationToken.None);
        }
        finally
        {
            mount.System.BetweenEvictSteps = null;
        }

        Assert.Equal(1, result.Evicted);
        Assert.True(mount.System.IsDataless("midway.txt"));
        Assert.Equal(700UL, (await Extension.StatAsync(mount.ItemId("midway.txt"))).Item?.Size);
    }

    [Fact]
    public async Task A_folder_poll_that_lands_while_a_newer_version_evicts_the_file_does_not_make_a_conflict_copy()
    {
        await mount.SeedAsync("newer-midway.txt", 1500, 83);
        await mount.WaitForPlaceholderAsync("newer-midway.txt");
        var id = mount.ItemId("newer-midway.txt");
        await mount.System.DownloadAsync(id);
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "newer-midway.txt")).Path?.State == "hot", "newer-midway.txt to be hot");
        var based = (await Extension.StatAsync(id)).Item?.ContentVersion ?? throw new InvalidDataException("No item.");

        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mount.System.BetweenEvictSteps = (id, async () =>
        {
            mount.System.BetweenEvictSteps = null;
            await mount.Adapter.PollNowAsync();
            polled.TrySetResult();
        });
        try
        {
            await mount.Server.SeedFileAsync(mount.Mount.Id, "newer-midway.txt", TestDevice.Random(1600, 84), mount.Other.Id);
            await Wait.UntilAsync(async () => (await Extension.StatAsync(id)).Item?.ContentVersion != based, "the catalog to move to the newer version");
        }
        finally
        {
            mount.System.BetweenEvictSteps = null;
        }

        Assert.True(polled.Task.IsCompleted);
        var item = (await Extension.StatAsync(id)).Item ?? throw new InvalidDataException("No item.");
        Assert.Equal("newer-midway.txt", item.Name);
        Assert.Equal(1600UL, item.Size);
        Assert.DoesNotContain(await Extension.ListAsync(WireIds.Root), i => i.Name.StartsWith("newer-midway (conflict", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_watcher_look_that_starts_just_before_an_eviction_and_reads_the_emptied_file_does_not_stop_it()
    {
        await mount.SeedAsync("look-evict.txt", 700, 12);
        await mount.WaitForPlaceholderAsync("look-evict.txt");
        var id = mount.ItemId("look-evict.txt");
        await mount.System.DownloadAsync(id);
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "look-evict.txt")).Path?.State == "hot", "look-evict.txt to be hot");

        // A look at the file passes its check that the system is not busy with it, and is held there. The system then
        // starts to evict, the file is emptied but still marked as holding content, and the look carries on from there.
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var carryOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        mount.Adapter.BeforeWatchedLook = async item =>
        {
            if (item == id && Interlocked.Exchange(ref held, 1) == 0)
            {
                looking.TrySetResult();
                await carryOn.Task;
            }
        };
        Task? look = null;
        mount.System.BetweenEvictSteps = (id, async () =>
        {
            carryOn.TrySetResult();
            await (look ?? Task.CompletedTask);
        });
        Drive.Sync.Control.EvictResult result;
        try
        {
            look = mount.Adapter.OnWatchedPathAsync("look-evict.txt", CancellationToken.None);
            await looking.Task.WaitAsync(TimeSpan.FromSeconds(30));
            result = await mount.Ours.EvictAsync(null, Path.Combine(mount.LinkPath, "look-evict.txt"), CancellationToken.None);
        }
        finally
        {
            mount.System.BetweenEvictSteps = null;
            mount.Adapter.BeforeWatchedLook = null;
            carryOn.TrySetResult();
        }

        await look;
        Assert.Equal(1, result.Evicted);
        Assert.True(mount.System.IsDataless("look-evict.txt"));
    }

    [Fact]
    public async Task An_edit_seen_just_as_the_system_is_asked_to_download_the_file_is_still_uploaded()
    {
        var item = await UserCreatesAsync(WireIds.Root, string.Empty, "edit-busy.txt", TestDevice.Random(900, 13));
        await Wait.UntilAsync(() => mount.ServerVersion("edit-busy.txt") == 1, "edit-busy.txt on the server");
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "edit-busy.txt")).Path?.State == "hot", "edit-busy.txt to be clean");

        // The first look at the user's edit has read it when the system is asked to download the file; that request
        // then fails and leaves the file as the user saved it.
        var begun = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        mount.Adapter.AfterObservedRead = id =>
        {
            if (id == item.Id && Interlocked.Exchange(ref held, 1) == 0)
            {
                begun.TrySetResult(mount.Adapter.BeginSystemOperation([id]));
            }
        };
        var edited = TestDevice.Random(950, 14);
        try
        {
            File.WriteAllBytes(mount.System.FullPath("edit-busy.txt"), edited);
            using var request = await begun.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            mount.Adapter.AfterObservedRead = null;
        }

        await Wait.UntilAsync(() => mount.ServerVersion("edit-busy.txt") == 2, "the edit on the server");
        Assert.Equal(edited, mount.Server.ReadFile(mount.Mount.Id, "edit-busy.txt"));
    }

    [Fact]
    public async Task A_second_device_taking_a_file_evicts_it_here()
    {
        await mount.SeedAsync("taken.txt", 900, 3);
        await mount.WaitForPlaceholderAsync("taken.txt");
        await mount.System.DownloadAsync(mount.ItemId("taken.txt"));
        await Wait.UntilAsync(
            () => mount.Ours.GetStatus(null, Path.Combine(mount.LinkPath, "taken.txt")).Path?.State == "hot", "taken.txt to be hot");

        await mount.Other.PullAsync("taken.txt");

        await Wait.UntilAsync(() => mount.System.IsDataless("taken.txt"), "taken.txt to go back to a placeholder here");
        Assert.Contains(mount.ItemId("taken.txt"), mount.System.Evictions);
    }

    [Fact]
    public async Task Changes_the_engine_makes_signal_the_system()
    {
        var before = mount.System.Signals;

        await mount.SeedAsync("signal.txt", 10);

        await Wait.UntilAsync(() => mount.System.Signals > before, "the system to be signalled");
    }

    [Fact]
    public async Task The_system_is_told_errors_are_resolved_once_the_mount_is_up()
    {
        await Wait.UntilAsync(() => mount.System.ResolvedErrors > 0, "errors to be resolved");
    }

    [Fact]
    public async Task A_request_for_an_unattached_domain_says_so()
    {
        var stranger = new ExtensionClient(mount.System.SocketPath, "nobody");

        var (reply, _) = await stranger.SendAsync(new WireRequest { Op = WireOps.Hello });

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.Unavailable, reply.Error?.Code);
    }

    [Fact]
    public async Task An_unknown_item_is_not_found_and_an_unknown_operation_is_invalid()
    {
        var (missing, _) = await Extension.SendAsync(new WireRequest { Op = WireOps.Fetch, Item = "nope" });
        var (unknown, _) = await Extension.SendAsync(new WireRequest { Op = "frobnicate" });

        Assert.Equal(WireErrorCodes.NotFound, missing.Error?.Code);
        Assert.Equal(WireErrorCodes.Invalid, unknown.Error?.Code);
    }

    [Fact]
    public async Task The_working_set_lists_every_item_at_every_depth_in_pages()
    {
        for (var i = 0; i < 5; i++)
        {
            await mount.SeedAsync($"ws/deep/w{i}.txt", 10, i);
        }

        await mount.WaitForPlaceholderAsync("ws/deep/w4.txt");
        var names = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var reply = await Extension.OkAsync(new WireRequest { Op = WireOps.List, Parent = WireIds.WorkingSet, Cursor = cursor, Limit = 3 });
            names.AddRange((reply.Items ?? []).Select(i => i.Name));
            cursor = reply.Cursor;
            pages++;
        }
        while (cursor is not null);

        Assert.Contains("ws", names);
        Assert.Contains("deep", names);
        Assert.Equal(5, names.Count(n => n.StartsWith('w') && n.EndsWith(".txt", StringComparison.Ordinal) && n.Length == 6));
        Assert.True(pages > 1);
    }

    [Fact]
    public async Task Hello_answers_with_the_current_anchor()
    {
        var hello = await Extension.OkAsync(new WireRequest { Op = WireOps.Hello });
        var later = await Extension.AnchorAsync();

        // The engine keeps working in the background, so the anchor may have moved on; it never moves back.
        var (epoch, sequence) = SplitAnchor(hello.Anchor);
        var (laterEpoch, laterSequence) = SplitAnchor(later);
        Assert.Equal(laterEpoch, epoch);
        Assert.True(sequence <= laterSequence);
    }

    private static (string Epoch, long Sequence) SplitAnchor(string? anchor)
    {
        var parts = (anchor ?? throw new InvalidDataException("No anchor.")).Split('.');
        return (parts[0], long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }
}
