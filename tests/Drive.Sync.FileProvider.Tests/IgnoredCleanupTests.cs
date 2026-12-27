using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.Rules;

namespace Drive.Sync.FileProvider.Tests;

public sealed class IgnoredCleanupTests(MountFixture fixture) : IClassFixture<MountFixture>
{
    [Fact]
    public async Task Ignored_items_age_by_write_in_the_domain_even_when_reads_are_unknown()
    {
        var path = fixture.System.FullPath("node_modules");
        Directory.CreateDirectory(path);
        var file = Path.Combine(path, "old.js");
        await File.WriteAllTextAsync(file, "old");
        var old = DateTime.UtcNow.AddDays(-8);
        File.SetLastWriteTimeUtc(file, old);
        Directory.SetLastWriteTimeUtc(path, old);
        Assert.False(fixture.Adapter.ReportsAccess);
        fixture.Ours.SetRules(MountFixture.DomainName, new RuleSet(DeleteIgnoredAfterDays: 7));
        await fixture.Ours.RunColdSweepAsync(MountFixture.DomainName, CancellationToken.None);
        Assert.True(Directory.Exists(path));
        fixture.Clock.Advance(TimeSpan.FromDays(8));
        await fixture.Ours.RunColdSweepAsync(MountFixture.DomainName, CancellationToken.None);
        Assert.False(Directory.Exists(path));
        Assert.True(Directory.Exists(fixture.LinkPath));
    }
}
