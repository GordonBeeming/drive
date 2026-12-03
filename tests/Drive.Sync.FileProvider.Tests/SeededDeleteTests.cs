using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>A delete the system sends for items another device made a moment ago.</summary>
public sealed class SeededDeleteTests(MountFixture mount) : IClassFixture<MountFixture>
{
    [Fact]
    public async Task A_folder_another_device_just_made_and_deleted_here_at_once_is_deleted_on_the_server()
    {
        await mount.SeedAsync("fresh/a.txt", 800, 94);
        await mount.WaitForPlaceholderAsync("fresh/a.txt");
        var id = mount.ItemId("fresh");
        var current = (await mount.Extension.StatAsync(id)).Item ?? throw new InvalidDataException("No folder.");

        // The system takes the item off the disk and then tells the extension; a folder left on the disk would be a
        // folder the user still has, which the adapter rightly finds and keeps.
        Directory.Delete(mount.System.FullPath("fresh"), recursive: true);

        await mount.Extension.OkAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = id, Recursive = true, BaseContentVersion = current.ContentVersion, BaseMetaVersion = current.MetaVersion,
        });

        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "fresh") is null, "the folder gone from the server");
        Assert.Null(mount.Server.Find(mount.Mount.Id, "fresh/a.txt"));
    }

    [Fact]
    public async Task A_file_another_device_just_made_and_deleted_here_at_once_is_deleted_on_the_server()
    {
        await mount.SeedAsync("fresh-file.txt", 800, 95);
        await mount.WaitForPlaceholderAsync("fresh-file.txt");
        var id = mount.ItemId("fresh-file.txt");
        var current = (await mount.Extension.StatAsync(id)).Item ?? throw new InvalidDataException("No file.");
        File.Delete(mount.System.FullPath("fresh-file.txt"));

        await mount.Extension.OkAsync(new WireRequest
        {
            Op = WireOps.Delete, Item = id, BaseContentVersion = current.ContentVersion, BaseMetaVersion = current.MetaVersion,
        });

        await Wait.UntilAsync(() => mount.Server.Find(mount.Mount.Id, "fresh-file.txt") is null, "the file gone from the server");
    }
}
