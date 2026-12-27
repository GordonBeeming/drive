using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.Rules;

namespace Drive.Sync.FileProvider.Tests;

public sealed class ProjectRetentionTests(MountFixture fixture) : IClassFixture<MountFixture>
{
    [Fact]
    public async Task A_cold_open_hydrates_its_project_and_activity_protects_the_project_and_ignored_files_until_cold()
    {
        var readme = await fixture.SeedAsync("project/README.md", seed: 3);
        var sibling = await fixture.SeedAsync("project/src/code.cs", seed: 4);
        await fixture.SeedAsync("project/package.json", seed: 5);
        await fixture.WaitForPlaceholderAsync("project/src/code.cs");
        await fixture.WaitForPlaceholderAsync("project/README.md");
        await fixture.WaitForPlaceholderAsync("project/package.json");

        fixture.Ours.SetRules(MountFixture.DomainName, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        var ignored = fixture.System.FullPath("project/node_modules");
        Directory.CreateDirectory(ignored);
        await File.WriteAllTextAsync(Path.Combine(ignored, "old.js"), "old");
        fixture.Clock.Advance(TimeSpan.FromDays(8));

        Assert.True(fixture.System.IsDataless("project/README.md"));
        await fixture.System.DownloadAsync(fixture.ItemId("project/README.md"));
        await Wait.UntilAsync(async () =>
        {
            if (fixture.Ours.GetStatus(null, null).Mounts[0].QueueDepth != 0)
            {
                return false;
            }

            foreach (var path in new[] { "project/README.md", "project/src/code.cs", "project/package.json" })
            {
                if (fixture.System.IsDataless(path)
                    || await fixture.Adapter.GetStateAsync(path, CancellationToken.None) is not { IsMaterialized: true, IsDirty: false })
                {
                    return false;
                }
            }

            return true;
        }, "project downloaded and observed by the adapter");
        Assert.Equal(readme, await File.ReadAllBytesAsync(fixture.System.FullPath("project/README.md")));
        Assert.Equal(sibling, await File.ReadAllBytesAsync(fixture.System.FullPath("project/src/code.cs")));

        Assert.Equal(0, await SweepAsync());
        Assert.True(Directory.Exists(ignored));
        fixture.Clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal(3, await SweepAsync());
        Assert.True(fixture.System.IsDataless("project/README.md"));
        Assert.True(fixture.System.IsDataless("project/src/code.cs"));
        Assert.False(Directory.Exists(ignored));
    }

    [Fact]
    public async Task Maintenance_does_not_inspect_or_remove_dataless_entries()
    {
        fixture.Ours.SetRules(MountFixture.DomainName, new RuleSet(DeleteIgnoredAfterDays: 7));
        var offline = fixture.System.FullPath("offline");
        var ignored = Path.Combine(offline, "node_modules");
        Directory.CreateDirectory(ignored);
        await File.WriteAllTextAsync(Path.Combine(ignored, "old.js"), "old");
        fixture.System.MarkDataless("offline");

        var direct = fixture.System.FullPath("node_modules");
        Directory.CreateDirectory(direct);
        await File.WriteAllTextAsync(Path.Combine(direct, "placeholder.js"), "placeholder");
        fixture.System.MarkDataless("node_modules/placeholder.js");

        fixture.Clock.Advance(TimeSpan.FromDays(8));
        await SweepAsync();
        Assert.True(Directory.Exists(ignored));
        Assert.True(File.Exists(Path.Combine(direct, "placeholder.js")));
    }

    private Task<int> SweepAsync() => fixture.Ours.RunColdSweepAsync(MountFixture.DomainName, CancellationToken.None);
}
