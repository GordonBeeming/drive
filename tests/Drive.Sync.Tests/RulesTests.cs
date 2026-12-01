using Drive.Sync.Rules;

namespace Drive.Sync.Tests;

public sealed class RulesTests
{
    private static RuleMatcher Matcher(RuleSet? rules = null) => new((rules ?? new RuleSet()).WithDefaults());

    [Theory]
    [InlineData("node_modules", true)]
    [InlineData("src/node_modules/x.js", true)]
    [InlineData("a/b/bin/Debug/app.dll", true)]
    [InlineData("obj", true)]
    [InlineData("sub/.DS_Store", true)]
    [InlineData("src/binary.txt", false)]
    [InlineData("src/app.cs", false)]
    [InlineData("", false)]
    public void Default_ignores_match_any_segment(string path, bool ignored)
    {
        Assert.Equal(ignored, Matcher().IsIgnored(path));
    }

    [Theory]
    [InlineData(".git", true)]
    [InlineData("App.sln", true)]
    [InlineData("App.slnx", true)]
    [InlineData("package.json", true)]
    [InlineData("package.jsonx", false)]
    [InlineData("README.md", false)]
    public void Default_root_markers(string name, bool marker)
    {
        Assert.Equal(marker, Matcher().IsRootMarker(name));
    }

    [Fact]
    public void Patterns_with_a_slash_match_the_whole_path_and_everything_under_it()
    {
        var matcher = Matcher(new RuleSet(IgnoreGlobs: ["build/**/out", "docs/*.tmp"]));

        Assert.True(matcher.IsIgnored("build/x/y/out"));
        Assert.True(matcher.IsIgnored("build/x/y/out/file.bin"));
        Assert.True(matcher.IsIgnored("docs/a.tmp"));
        Assert.False(matcher.IsIgnored("docs/sub/a.tmp"));
        Assert.False(matcher.IsIgnored("other/build/x/out"));
    }

    [Fact]
    public void Merge_changes_only_the_members_that_are_set()
    {
        var merged = RuleSet.Defaults.Merge(new RuleSet(ColdAfterDays: 7));

        Assert.Equal(7, merged.ColdAfterDays);
        Assert.Equal(RuleSet.Defaults.IgnoreGlobs, merged.IgnoreGlobs);
        Assert.Equal(RuleSet.Defaults.RootMarkers, merged.RootMarkers);
        Assert.Equal(TimeSpan.FromDays(7), Matcher(merged).ColdAfter);
    }
}
