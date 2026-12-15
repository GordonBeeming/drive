using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>
/// What the working-set enumerator is told about folders. None of these tests applies changes to the fake system, so the
/// requests below are the only deliveries there are.
/// </summary>
public sealed class TouchedFolderTests(MountFixture mount) : IClassFixture<MountFixture>
{
    private async Task<WireItem> RootFolderAsync(string name)
    {
        WireItem? found = null;
        await Wait.UntilAsync(
            async () => (found = (await mount.Extension.ListAsync(WireIds.Root)).FirstOrDefault(i => i.Name == name)) is not null,
            $"{name} in the catalog");
        return found ?? throw new InvalidOperationException("Unreachable.");
    }

    private async Task WaitForChildAsync(string folderId, string name) =>
        await Wait.UntilAsync(async () => (await mount.Extension.ListAsync(folderId)).Any(i => i.Name == name), $"{name} in the catalog");

    /// <summary>Every item the requests from <paramref name="since"/> report, in order, and the anchor they end at.</summary>
    private async Task<(List<WireItem> Items, string Anchor)> ChangesAsync(string since, bool workingSet)
    {
        var items = new List<WireItem>();
        while (true)
        {
            var reply = await mount.Extension.ChangesAsync(since, workingSet);
            items.AddRange(reply.Items ?? []);
            since = reply.Anchor ?? throw new InvalidDataException("No anchor.");
            if (reply.More != true)
            {
                return (items, since);
            }
        }
    }

    [Fact]
    public async Task A_folder_the_working_set_was_given_is_reported_again_after_a_new_child_with_its_new_version_and_a_delete_carrying_it_is_accepted()
    {
        var start = await mount.Extension.AnchorAsync();
        await mount.SeedAsync("touched/old.txt", 500, 31);
        var folder = await RootFolderAsync("touched");
        await WaitForChildAsync(folder.Id, "old.txt");

        var (first, anchor) = await ChangesAsync(start, workingSet: true);
        var held = Assert.Single(first, i => i.Id == folder.Id);

        await mount.SeedAsync("touched/new.txt", 700, 32);
        await WaitForChildAsync(folder.Id, "new.txt");

        var (second, _) = await ChangesAsync(anchor, workingSet: true);
        var reported = Assert.Single(second, i => i.Id == folder.Id);
        Assert.True(second.FindIndex(i => i.Name == "new.txt") is var child && child >= 0 && second.IndexOf(reported) > child, "the folder follows the child");
        Assert.NotEqual(held.ContentVersion, reported.ContentVersion);
        Assert.Equal(reported.ContentVersion, (await mount.Extension.StatAsync(folder.Id)).Item?.ContentVersion);

        var (reply, _) = await mount.Extension.SendAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = folder.Id, Recursive = true, BaseContentVersion = reported.ContentVersion, BaseMetaVersion = reported.MetaVersion,
        });
        Assert.True(reply.Ok, reply.Error?.Message);
    }

    [Fact]
    public async Task A_folder_touched_between_two_working_set_requests_is_reported_by_the_second_even_when_the_first_reached_past_it()
    {
        var start = await mount.Extension.AnchorAsync();
        await mount.SeedAsync("between/old.txt", 500, 33);
        var folder = await RootFolderAsync("between");
        await WaitForChildAsync(folder.Id, "old.txt");
        var (first, anchor) = await ChangesAsync(start, workingSet: true);
        var held = Assert.Single(first, i => i.Id == folder.Id);

        await mount.SeedAsync("between/new.txt", 700, 34);
        await WaitForChildAsync(folder.Id, "new.txt");

        var (second, _) = await ChangesAsync(anchor, workingSet: true);
        Assert.NotEqual(held.ContentVersion, Assert.Single(second, i => i.Id == folder.Id).ContentVersion);
    }

    [Fact]
    public async Task A_container_enumerators_request_does_not_make_an_undelivered_folder_look_delivered()
    {
        var start = await mount.Extension.AnchorAsync();
        await mount.SeedAsync("undelivered/first.txt", 300, 41);
        var folder = await RootFolderAsync("undelivered");
        await WaitForChildAsync(folder.Id, "first.txt");

        // A container enumerator reads the same feed from its own anchor and keeps only its folder's items.
        await ChangesAsync(start, workingSet: false);
        await mount.SeedAsync("undelivered/second.txt", 300, 42);
        await WaitForChildAsync(folder.Id, "second.txt");

        var (items, _) = await ChangesAsync(start, workingSet: true);
        var names = items.Select(i => i.Name).ToList();
        Assert.Contains("undelivered", names);
        Assert.Contains("first.txt", names);
        Assert.Contains("second.txt", names);
        Assert.True(names.IndexOf("undelivered") < names.IndexOf("first.txt") && names.IndexOf("undelivered") < names.IndexOf("second.txt"), string.Join(",", names));
    }

    [Fact]
    public async Task A_folder_in_a_working_set_reply_that_never_arrived_still_comes_before_a_child_added_since()
    {
        var start = await mount.Extension.AnchorAsync();
        await mount.SeedAsync("lost/first.txt", 300, 45);
        var folder = await RootFolderAsync("lost");
        await WaitForChildAsync(folder.Id, "first.txt");

        // The reply to this request is the one that is lost: the system never moves on to the anchor it ends at.
        await ChangesAsync(start, workingSet: true);
        await mount.SeedAsync("lost/second.txt", 300, 46);
        await WaitForChildAsync(folder.Id, "second.txt");

        var (items, _) = await ChangesAsync(start, workingSet: true);
        var names = items.Select(i => i.Name).ToList();
        Assert.Contains("lost", names);
        Assert.Contains("first.txt", names);
        Assert.Contains("second.txt", names);
        Assert.True(names.IndexOf("lost") < names.IndexOf("first.txt") && names.IndexOf("lost") < names.IndexOf("second.txt"), string.Join(",", names));
        Assert.Equal((await mount.Extension.StatAsync(folder.Id)).Item?.ContentVersion, items.Single(i => i.Id == folder.Id).ContentVersion);
    }

    [Fact]
    public async Task A_request_that_does_not_say_it_is_the_working_set_is_treated_as_one_that_delivers_nothing()
    {
        var start = await mount.Extension.AnchorAsync();
        await mount.SeedAsync("legacy/a.txt", 300, 43);
        var folder = await RootFolderAsync("legacy");
        await WaitForChildAsync(folder.Id, "a.txt");
        var reply = await mount.Extension.OkAsync(new WireRequest { Op = WireOps.Changes, Since = start });
        Assert.Contains(reply.Items ?? [], i => i.Id == folder.Id);

        await mount.SeedAsync("legacy/b.txt", 300, 44);
        await WaitForChildAsync(folder.Id, "b.txt");

        var (items, _) = await ChangesAsync(start, workingSet: true);
        var names = items.Select(i => i.Name).ToList();
        Assert.Contains("legacy", names);
        Assert.Contains("a.txt", names);
        Assert.Contains("b.txt", names);
        Assert.True(names.IndexOf("legacy") < names.IndexOf("a.txt") && names.IndexOf("legacy") < names.IndexOf("b.txt"), string.Join(",", names));
    }
}
