using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

public class ReleaseCatalogTests
{
    private static readonly ReleasesConfig Two = new()
    {
        Items =
        [
            new ReleaseConfig { Name = "7.14", Branch = "release/7.14", Iteration = "Shop\\2026\\7.14", State = ReleaseStates.Current },
            new ReleaseConfig { Name = "7.15", Branch = "release/7.15", Iteration = "7.15", State = ReleaseStates.Upcoming },
        ],
        DefaultForNewTasks = "7.15",
    };

    [Fact]
    public void A_release_label_puts_a_task_in_the_release_and_wins_over_the_iteration()
    {
        var catalog = new ReleaseCatalog(Two);

        Assert.Equal("7.15", catalog.ReleaseOf(["bug", "release:7.15"], "Shop\\2026\\7.14"));
        Assert.Equal("7.14", catalog.ReleaseOf(["Release:7.14"], null));
    }

    [Fact]
    public void The_iteration_matches_on_the_whole_path_or_its_last_segment()
    {
        var catalog = new ReleaseCatalog(Two);

        Assert.Equal("7.14", catalog.ReleaseOf([], "Shop\\2026\\7.14"));
        Assert.Equal("7.15", catalog.ReleaseOf([], "Other\\2026\\7.15"));
        Assert.Null(catalog.ReleaseOf([], "Shop\\2026\\7.16"));
    }

    [Fact]
    public void A_label_for_an_unknown_release_and_no_iteration_means_no_release()
    {
        Assert.Null(new ReleaseCatalog(Two).ReleaseOf(["release:9.9"], null));
        Assert.Null(new ReleaseCatalog(null).ReleaseOf(["release:7.14"], "7.14"));
    }

    [Theory]
    [InlineData(null, "7.14", true)]
    [InlineData("all", null, true)]
    [InlineData("7.14", "7.14", true)]
    [InlineData("7.14", "7.15", false)]
    [InlineData("7.14", null, false)]
    [InlineData("none", null, true)]
    [InlineData("none", "7.14", false)]
    public void A_selection_shows_the_tasks_of_its_release(string? selection, string? release, bool shown) =>
        Assert.Equal(shown, ReleaseCatalog.Matches(selection, release));

    [Fact]
    public void A_task_of_release_B_builds_on_the_branch_of_B_and_a_task_without_release_keeps_the_base_branch()
    {
        var catalog = new ReleaseCatalog(Two);

        Assert.Equal("release/7.15", catalog.BranchOf(["release:7.15"], null));
        Assert.Equal("release/7.14", catalog.BranchOf([], "Shop\\2026\\7.14"));
        Assert.Null(catalog.BranchOf(["bug"], null));
        Assert.Null(catalog.BranchOf(["release:9.9"], "Shop\\2026\\9.9"));
    }

    [Fact]
    public void The_current_release_is_the_one_in_state_current()
    {
        Assert.Equal("7.14", new ReleaseCatalog(Two).Current?.Name);
        Assert.Null(new ReleaseCatalog(new ReleasesConfig()).Current);
    }

    [Fact]
    public void A_new_task_gets_the_default_release_only_when_it_names_none()
    {
        var catalog = new ReleaseCatalog(Two);

        Assert.Equal(["bug", "release:7.15"], catalog.WithDefault(["bug"]));
        Assert.Equal(["release:7.14"], catalog.WithDefault(["release:7.14"]));
        Assert.Equal(["x"], new ReleaseCatalog(new ReleasesConfig()).WithDefault(["x"]));
    }

    [Fact]
    public void A_valid_definition_has_no_problem_and_a_project_without_releases_is_valid()
    {
        Assert.Empty(ReleaseCatalog.Validate(Two));
        Assert.Empty(ReleaseCatalog.Validate(new ReleasesConfig()));
    }

    [Fact]
    public void Every_wrong_definition_is_named()
    {
        var bad = new ReleasesConfig
        {
            Items =
            [
                new ReleaseConfig { Name = "a", Branch = "", State = "soon" },
                new ReleaseConfig { Name = "A", Branch = "b", State = ReleaseStates.Current },
                new ReleaseConfig { Name = "c", Branch = "c", State = ReleaseStates.Current, Start = new DateOnly(2026, 5, 2), End = new DateOnly(2026, 5, 1) },
            ],
            DefaultForNewTasks = "zzz",
        };

        var problems = ReleaseCatalog.Validate(bad);

        Assert.Contains(problems, p => p.Contains("used twice", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("branch is empty", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("state is \"soon\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("more than one release is current", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("end date", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("defaultForNewTasks", StringComparison.Ordinal));
    }

    [Fact]
    public void The_config_file_reads_releases_with_dates_and_reports_problems_through_the_loader()
    {
        var config = ConfigLoader.Parse("""
            { "releases": { "defaultForNewTasks": "7.15", "items": [
              { "name": "7.14", "branch": "release/7.14", "state": "shipped", "start": "2026-04-01", "end": "2026-04-30" },
              { "name": "7.15", "branch": "release/7.15", "state": "current", "iteration": "7.15" } ] } }
            """);

        Assert.Equal(2, config.Releases.Items.Count);
        Assert.Equal(new DateOnly(2026, 4, 30), config.Releases.Items[0].End);
        Assert.Equal("7.15", new ReleaseCatalog(config.Releases).Current?.Name);
        Assert.DoesNotContain(ConfigLoader.Validate(config), p => p.Contains("releases", StringComparison.Ordinal));

        var broken = ConfigLoader.Parse("""{ "releases": { "items": [ { "name": "x" } ] } }""");
        Assert.Contains(ConfigLoader.Validate(broken), p => p.Contains("branch is empty", StringComparison.Ordinal));
    }

    private sealed class FakeBranches(params string[] names) : Autopilot.Core.Git.IRemoteBranchReader
    {
        public IReadOnlyList<string> ReadOriginBranches(string repositoryFolder) => names;
    }

    private static readonly string[] RemoteBranches = ["main", "release/2026.2", "release/2026.1", "release/2026/deep", "feature/x"];

    [Fact]
    public void Without_a_branch_pattern_the_list_is_exactly_the_hand_defined_releases()
    {
        var catalog = ReleaseCatalog.For(Two, "x", new FakeBranches(RemoteBranches));

        Assert.Equal(Two.Items, catalog.Items);
        Assert.All(Two.Items, r => Assert.False(catalog.IsDiscovered(r)));
    }

    [Fact]
    public void A_branch_pattern_lists_one_upcoming_release_for_each_matching_remote_branch()
    {
        var catalog = ReleaseCatalog.For(new ReleasesConfig { BranchPattern = "release/*" }, "x", new FakeBranches(RemoteBranches));

        Assert.Equal(["2026.1", "2026.2"], catalog.Items.Select(r => r.Name).ToArray());
        Assert.Equal(["release/2026.1", "release/2026.2"], catalog.Items.Select(r => r.Branch).ToArray());
        Assert.All(catalog.Items, r => { Assert.Equal(ReleaseStates.Upcoming, r.State); Assert.True(catalog.IsDiscovered(r)); });
        Assert.Equal("release/2026.2", catalog.BranchOf(["release:2026.2"], null));
    }

    [Fact]
    public void The_star_may_sit_inside_the_name_and_the_part_it_matched_is_the_name()
    {
        var found = ReleaseCatalog.Discover("rel-*-final", ["rel-1.0-final", "rel-1.0", "other"]);

        Assert.Equal(["1.0"], found.Select(r => r.Name).ToArray());
    }

    [Fact]
    public void A_hand_defined_release_wins_over_a_discovered_one_with_the_same_name_or_branch_and_nothing_discovered_is_current_or_default()
    {
        var config = new ReleasesConfig
        {
            Items =
            [
                new ReleaseConfig { Name = "2026.1", Branch = "custom/one", State = ReleaseStates.Shipped },
                new ReleaseConfig { Name = "mine", Branch = "release/2026.2", State = ReleaseStates.Current },
            ],
            DefaultForNewTasks = "mine",
            BranchPattern = "release/*",
        };

        var catalog = ReleaseCatalog.For(config, "x", new FakeBranches("release/2026.1", "release/2026.2", "release/2026.3"));

        Assert.Equal(["2026.1", "mine", "2026.3"], catalog.Items.Select(r => r.Name).ToArray());
        Assert.Equal("custom/one", catalog.Find("2026.1")!.Branch);
        Assert.Equal(ReleaseStates.Shipped, catalog.Find("2026.1")!.State);
        Assert.Equal("mine", catalog.Current?.Name);
        Assert.Equal("mine", catalog.DefaultForNewTasks?.Name);
        Assert.False(catalog.IsDiscovered(catalog.Find("mine")!));
        Assert.True(catalog.IsDiscovered(catalog.Find("2026.3")!));
    }

    [Fact]
    public void Only_a_hand_defined_release_can_be_the_default_even_when_a_discovered_one_has_that_name()
    {
        var config = new ReleasesConfig { DefaultForNewTasks = "2026.1", BranchPattern = "release/*" };

        var catalog = ReleaseCatalog.For(config, "x", new FakeBranches("release/2026.1"));

        Assert.Null(catalog.DefaultForNewTasks);
        Assert.Null(catalog.Current);
        Assert.Contains(ReleaseCatalog.Validate(config), p => p.Contains("defaultForNewTasks", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("release")]
    [InlineData("release/*/*")]
    [InlineData("release/ *")]
    [InlineData("release/[a]*")]
    [InlineData("/release/*")]
    [InlineData("rel..ease/*")]
    public void An_empty_or_invalid_branch_pattern_is_a_config_problem(string pattern)
    {
        var problems = ConfigLoader.Validate(ConfigLoader.Parse($$"""{ "releases": { "branchPattern": "{{pattern}}" } }"""));

        Assert.Contains(problems, p => p.Contains("releases.branchPattern", StringComparison.Ordinal));
    }

    [Fact]
    public void A_valid_branch_pattern_is_read_from_the_config_file_and_an_unset_one_is_not_a_problem()
    {
        var config = ConfigLoader.Parse("""{ "releases": { "branchPattern": "release/*" } }""");

        Assert.Equal("release/*", config.Releases.BranchPattern);
        Assert.DoesNotContain(ConfigLoader.Validate(config), p => p.Contains("branchPattern", StringComparison.Ordinal));
        Assert.Null(ConfigLoader.Parse("{}").Releases.BranchPattern);
        Assert.DoesNotContain(ConfigLoader.Validate(ConfigLoader.Parse("{}")), p => p.Contains("branchPattern", StringComparison.Ordinal));
    }}
