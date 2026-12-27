using Drive.Sync.Rules;

namespace Drive.Sync.Tests;

public sealed class RulesTests
{
    [Fact]
    public void Interrupted_cleanup_recovery_copies_never_sync_even_after_rules_change()
    {
        var rules = Matcher(new RuleSet(IgnoreGlobs: []));
        var recovered = Drive.Sync.Folder.FolderFs.IgnoredRecoveryName(".env");
        Assert.True(rules.IsIgnored(recovered));
        Assert.True(rules.IsIgnored($"app/{recovered}/secrets"));
        Assert.False(rules.IsIgnored($"app/other-{recovered}"));
    }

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

    [Theory]
    [InlineData(".env", true)]
    [InlineData("app/.env", true)]
    [InlineData("a/b/c/.env", true)]
    [InlineData("app/env", false)]
    public void A_double_star_prefix_matches_at_the_top_of_the_mount_too(string path, bool ignored)
    {
        Assert.Equal(ignored, Matcher(new RuleSet(IgnoreGlobs: ["**/.env"])).IsIgnored(path));
    }

    [Theory]
    [InlineData("src/.env", true)]
    [InlineData("src/a/.env", true)]
    [InlineData("src/a/b/.env", true)]
    [InlineData(".env", false)]
    [InlineData("lib/.env", false)]
    [InlineData("src/a.env", false)]
    public void A_double_star_inside_a_pattern_also_matches_no_folder_at_all(string path, bool ignored)
    {
        Assert.Equal(ignored, Matcher(new RuleSet(IgnoreGlobs: ["src/**/.env"])).IsIgnored(path));
    }

    [Theory]
    [InlineData("node_modules/x.js", true)]
    [InlineData("packages/web/node_modules/x.js", true)]
    [InlineData("src/node_modules", true)]
    [InlineData("src/my_node_modules/x.js", false)]
    public void A_name_with_a_trailing_slash_means_a_folder_of_that_name_at_any_depth(string path, bool ignored)
    {
        Assert.Equal(ignored, Matcher(new RuleSet(IgnoreGlobs: ["node_modules/"])).IsIgnored(path));
    }

    [Theory]
    [InlineData("build/out/a.o", true)]
    [InlineData("src/build/out/a.o", false)]
    [InlineData("/dist/x.js", false)]
    public void A_pattern_with_a_slash_inside_it_is_matched_from_the_top_of_the_mount(string path, bool ignored)
    {
        Assert.Equal(ignored, Matcher(new RuleSet(IgnoreGlobs: ["build/out"])).IsIgnored(path));
    }

    [Fact]
    public void A_pattern_with_a_nested_path_after_a_double_star_matches_wherever_that_path_occurs()
    {
        var matcher = Matcher(new RuleSet(IgnoreGlobs: ["**/target/debug"]));

        Assert.True(matcher.IsIgnored("target/debug/x"));
        Assert.True(matcher.IsIgnored("crates/a/target/debug/x"));
        Assert.False(matcher.IsIgnored("crates/a/target/release/x"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(36_501)]
    [InlineData(int.MaxValue)]
    public void A_cold_after_age_that_cannot_be_a_time_span_is_refused_before_it_is_stored(int days)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuleSet(ColdAfterDays: days).Validate());
    }

    [Fact]
    public void A_huge_stored_age_still_builds_a_matcher()
    {
        Assert.Equal(TimeSpan.FromDays(36_500), Matcher(new RuleSet(ColdAfterDays: int.MaxValue)).ColdAfter);
    }

    [Fact]
    public void A_decomposed_ignore_pattern_ignores_a_composed_path_and_the_reverse()
    {
        var decomposedRule = Matcher(new RuleSet { IgnoreGlobs = ["cafe\u0301*"] });
        var composedRule = Matcher(new RuleSet { IgnoreGlobs = ["docs/caf\u00E9.txt"] });

        Assert.True(decomposedRule.IsIgnored("caf\u00E9 notes.txt"));
        Assert.True(decomposedRule.IsIgnored("cafe\u0301 notes.txt"));
        Assert.True(composedRule.IsIgnored("docs/cafe\u0301.txt"));
        Assert.True(composedRule.IsIgnored("docs/caf\u00E9.txt"));
        Assert.False(composedRule.IsIgnored("docs/CAF\u00C9.txt"));
    }

    [Fact]
    public void A_root_marker_matches_by_either_spelling()
    {
        var matcher = Matcher(new RuleSet { RootMarkers = ["cafe\u0301.proj"] });

        Assert.True(matcher.IsRootMarker("caf\u00E9.proj"));
        Assert.True(matcher.IsRootMarker("cafe\u0301.proj"));
    }

    [Fact]
    public void A_no_pull_marker_is_matched_like_a_root_marker_and_there_is_none_by_default()
    {
        Assert.False(Matcher(RuleSet.Defaults).IsNoPullMarker(".drive-no-pull"));
        Assert.False(Matcher(new RuleSet()).IsNoPullMarker(".drive-no-pull"));

        var matcher = Matcher(new RuleSet { NoPullMarkers = [".drive-no-pull", "*.big"] });
        Assert.True(matcher.IsNoPullMarker(".drive-no-pull"));
        Assert.True(matcher.IsNoPullMarker("archive.big"));
        Assert.False(matcher.IsNoPullMarker("index.html"));
        Assert.False(matcher.IsRootMarker(".drive-no-pull"));
    }

    [Fact]
    public void Merge_keeps_the_no_pull_markers_unless_new_ones_are_given()
    {
        var set = RuleSet.Defaults.Merge(new RuleSet(NoPullMarkers: [".drive-no-pull"]));
        Assert.Equal([".drive-no-pull"], set.NoPullMarkers);
        Assert.Equal(RuleSet.Defaults.RootMarkers, set.RootMarkers);

        Assert.Equal([".drive-no-pull"], set.Merge(new RuleSet(ColdAfterDays: 7)).NoPullMarkers);
        Assert.Equal(["other"], set.Merge(new RuleSet(NoPullMarkers: ["other"])).NoPullMarkers);
    }
}
