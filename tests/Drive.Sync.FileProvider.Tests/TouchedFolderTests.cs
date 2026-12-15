using Drive.Sync.FileProvider.Tests.Support;

namespace Drive.Sync.FileProvider.Tests;

public sealed class TouchedFolderTests(MountFixture mount) : IClassFixture<MountFixture>
{
    [Fact]
    public async Task A_folder_that_gained_a_child_is_in_the_next_change_enumeration_with_its_new_content_version_after_the_child()
    {
        await mount.SeedAsync("touched/old.txt", 500, 31);
        await mount.WaitForPlaceholderAsync("touched/old.txt");

        // The system has taken what is there: its next request for changes starts after the folder.
        await mount.System.ApplyChangesAsync();
        var folderId = mount.ItemId("touched");
        var held = (await mount.Extension.StatAsync(folderId)).Item ?? throw new InvalidDataException("No folder.");
        var anchor = await mount.Extension.AnchorAsync();

        await mount.SeedAsync("touched/new.txt", 700, 32);
        await mount.WaitForPlaceholderAsync("touched/new.txt");

        var changes = await mount.Extension.ChangesAsync(anchor);
        var items = changes.Items ?? [];
        var folder = Assert.Single(items, i => i.Id == folderId);
        var childAt = items.ToList().FindIndex(i => i.Name == "new.txt");
        var folderAt = items.ToList().IndexOf(folder);
        Assert.True(childAt >= 0 && folderAt > childAt, "the folder follows the child in the enumeration");
        Assert.NotEqual(held.ContentVersion, folder.ContentVersion);
        Assert.Equal((await mount.Extension.StatAsync(folderId)).Item?.ContentVersion, folder.ContentVersion);
    }
}

public sealed class NewFolderOrderTests(MountFixture mount) : IClassFixture<MountFixture>
{
    [Fact]
    public async Task A_folder_the_system_has_not_taken_yet_still_comes_before_the_files_in_it()
    {
        var anchor = await mount.Extension.AnchorAsync();

        await mount.SeedAsync("brandnew/a.txt", 300, 41);
        await mount.SeedAsync("brandnew/b.txt", 300, 42);
        await mount.WaitForPlaceholderAsync("brandnew/b.txt");

        var names = new List<string>();
        var since = anchor;
        while (true)
        {
            var reply = await mount.Extension.ChangesAsync(since);
            names.AddRange((reply.Items ?? []).Select(i => i.Name));
            since = reply.Anchor ?? throw new InvalidDataException("No anchor.");
            if (reply.More != true)
            {
                break;
            }
        }

        Assert.True(names.IndexOf("brandnew") < names.IndexOf("a.txt"), string.Join(",", names));
    }
}
