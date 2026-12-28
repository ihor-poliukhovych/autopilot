using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests.Gate;

public sealed class GateScopeSelectorTests
{
    // Core <- Web <- Web.Tests ; Core <- Core.Tests ; Util (nobody references it) ; Util.Tests -> Util
    private static ProjectGraph Graph() => new(
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["src/Core/Core.csproj"] = [],
            ["src/Web/Web.csproj"] = ["src/Core/Core.csproj"],
            ["src/Util/Util.csproj"] = [],
            ["tests/Core.Tests/Core.Tests.csproj"] = ["src/Core/Core.csproj"],
            ["tests/Web.Tests/Web.Tests.csproj"] = ["src/Web/Web.csproj"],
            ["tests/Util.Tests/Util.Tests.csproj"] = ["src/Util/Util.csproj"],
        },
        new HashSet<string>(["tests/Core.Tests/Core.Tests.csproj", "tests/Web.Tests/Web.Tests.csproj", "tests/Util.Tests/Util.Tests.csproj"]));

    private static FileChange Change(string path, FileChangeKind kind = FileChangeKind.Modified, string? old = null) => new(path, kind, 1, 0, old);

    private static TestPlan Select(string scope, params FileChange[] changes) => GateScopeSelector.Select(scope, changes, Graph());

    [Fact]
    public void Config_defaults_to_full_and_rejects_unknown_values()
    {
        Assert.Equal("full", new GateConfig().Scope);
        var problems = ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { Scope = "partial" } });
        Assert.Contains(problems, p => p.Contains("gate.scope", StringComparison.Ordinal));
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { Scope = "affected" } }), p => p.Contains("gate.scope", StringComparison.Ordinal));
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { Scope = "ci" } }), p => p.Contains("gate.scope", StringComparison.Ordinal));
    }

    private static IReadOnlyList<TestSource> UtilTestSources(string project) => project == "tests/Util.Tests/Util.Tests.csproj"
        ?
        [
            new("tests/Util.Tests/WidgetTests.cs", "namespace Util.Tests;\npublic class WidgetTests { [Fact] public void A() { new Widget(); } }\n"),
            new("tests/Util.Tests/GadgetTests.cs", "namespace Util.Tests;\npublic class GadgetTests { [Fact] public void B() { new Gadget(); } }\n"),
            new("tests/Util.Tests/NewTests.cs", "namespace Util.Tests;\npublic class NewTests { [Fact] public void C() { } }\n"),
        ]
        : [];

    // Issue 973: the limit holds for a change of C# files alone, not only for web files.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void The_class_filter_of_changed_C_sharp_files_is_left_off_only_over_the_limit(int over, bool filtered)
    {
        // 100 classes whose filter is exactly 7000 characters, plus `over`.
        var classes = Enumerable.Range(0, 100).Select(i => $"W{i:D3}".PadRight(i == 0 ? 39 + over : 38, 'x')).ToList();
        IReadOnlyList<TestSource> Many(string project) => project == "tests/Util.Tests/Util.Tests.csproj"
            ? [.. classes.Select(c => new TestSource($"tests/Util.Tests/{c}.cs", $"namespace Util.Tests;\npublic class {c} {{ [Fact] public void A() {{ new Widget(); }} }}\n"))]
            : [];

        var plan = GateScopeSelector.Select("ci", [Change("src/Util/Widget.cs")], Graph(), testSources: Many);

        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.TestProjects);
        Assert.Equal(filtered, plan.TestFilters.ContainsKey("tests/Util.Tests/Util.Tests.csproj"));
        if (filtered)
        {
            Assert.Equal(7000, plan.TestFilters["tests/Util.Tests/Util.Tests.csproj"].Length);
        }
        else
        {
            Assert.Contains("all tests (the filter of its 100 covering test classes is too long for a command line)", plan.Description, StringComparison.Ordinal);
        }
    }

    // ADR 0236: the ci scope narrows the affected test projects to the test classes that cover the change.
    [Fact]
    public void Scope_ci_runs_only_the_test_classes_of_a_one_class_change_and_the_classes_the_change_added()
    {
        var plan = GateScopeSelector.Select("ci", [Change("src/Util/Widget.cs")], Graph(), testSources: UtilTestSources);

        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.TestProjects);
        Assert.Equal("FullyQualifiedName~Util.Tests.WidgetTests.", plan.TestFilters["tests/Util.Tests/Util.Tests.csproj"]);
        Assert.Contains("gate scope: ci", plan.Description, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName~Util.Tests.WidgetTests.", plan.Description, StringComparison.Ordinal);

        var withNew = GateScopeSelector.Select("ci", [Change("src/Util/Widget.cs"), Change("tests/Util.Tests/NewTests.cs", FileChangeKind.Added)], Graph(), testSources: UtilTestSources);
        Assert.Equal("FullyQualifiedName~Util.Tests.NewTests.|FullyQualifiedName~Util.Tests.WidgetTests.", withNew.TestFilters["tests/Util.Tests/Util.Tests.csproj"]);

        Assert.Equal("dotnet test \"p.csproj\" -c Release --filter \"(FullyQualifiedName~A.)&Category!=E2E\" --no-build",
            GateFactsCollector.AffectedTestCommand("dotnet test -c Release", "p.csproj", classFilter: "FullyQualifiedName~A."));
    }

    [Fact]
    public void Scope_ci_builds_only_for_documentation_and_for_a_change_no_test_class_covers_and_leaves_scope_affected_unfiltered()
    {
        var docs = GateScopeSelector.Select("ci", [Change("docs/GATE.md")], Graph(), testSources: UtilTestSources);
        Assert.True(docs.BuildOnly);
        Assert.Contains("gate scope: ci", docs.Description, StringComparison.Ordinal);

        var uncovered = GateScopeSelector.Select("ci", [Change("src/Util/Nothing.cs")], Graph(), testSources: UtilTestSources);
        Assert.True(uncovered.BuildOnly);
        Assert.Equal(["src/Util/Util.csproj"], uncovered.UncoveredProjects);

        var affected = GateScopeSelector.Select("affected", [Change("src/Util/Widget.cs")], Graph(), testSources: UtilTestSources);
        Assert.Empty(affected.TestFilters);
        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], affected.TestProjects);
    }

    [Fact]
    public void Scope_full_selects_everything()
    {
        var plan = Select("full", Change("src/Util/A.cs"));
        Assert.False(plan.IsAffected);
        Assert.Contains("gate scope: full", plan.Description);
    }

    [Fact]
    public void Unknown_scope_runs_full()
    {
        Assert.False(Select("bogus", Change("src/Util/A.cs")).IsAffected);
    }

    [Fact]
    public void A_changed_test_source_with_the_end_to_end_trait_runs_its_project_unfiltered_and_the_log_says_so()
    {
        var changes = new[] { Change("tests/Util.Tests/SlowTests.cs"), Change("tests/Core.Tests/FastTests.cs") };

        var plan = GateScopeSelector.Select("affected", changes, Graph(), path => path.EndsWith("SlowTests.cs", StringComparison.Ordinal));

        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.UnfilteredTestProjects);
        Assert.Contains("end-to-end classes run too in tests/Util.Tests/Util.Tests.csproj", plan.Description, StringComparison.Ordinal);
        Assert.Empty(GateScopeSelector.Select("affected", changes, Graph()).UnfilteredTestProjects);
        Assert.Equal("dotnet test \"p.csproj\" -c Release --no-build",
            GateFactsCollector.AffectedTestCommand("dotnet test -c Release", "p.csproj", includeSlow: true));
    }

    [Fact]
    public void Changed_source_selects_only_test_projects_that_reference_it()
    {
        var plan = Select("affected", Change("src/Util/A.cs"));
        Assert.True(plan.IsAffected);
        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.TestProjects);
        Assert.Contains("gate scope: affected", plan.Description);
    }

    // The layout of this repository: Cli references Web, Core, ClaudeCode, Diagnostics and AzureDevOps; Web references Core.
    private static ProjectGraph SolutionGraph() => new(
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["src/Autopilot.Core/Autopilot.Core.csproj"] = [],
            ["src/Autopilot.Web/Autopilot.Web.csproj"] = ["src/Autopilot.Core/Autopilot.Core.csproj"],
            ["src/Autopilot.ClaudeCode/Autopilot.ClaudeCode.csproj"] = ["src/Autopilot.Core/Autopilot.Core.csproj"],
            ["src/Autopilot.Cli/Autopilot.Cli.csproj"] = ["src/Autopilot.Core/Autopilot.Core.csproj", "src/Autopilot.Web/Autopilot.Web.csproj", "src/Autopilot.ClaudeCode/Autopilot.ClaudeCode.csproj"],
            ["tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj"] = ["src/Autopilot.Core/Autopilot.Core.csproj"],
            ["tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj"] = ["src/Autopilot.Web/Autopilot.Web.csproj"],
            ["tests/Autopilot.ClaudeCode.Tests/Autopilot.ClaudeCode.Tests.csproj"] = ["src/Autopilot.ClaudeCode/Autopilot.ClaudeCode.csproj", "src/Autopilot.Core/Autopilot.Core.csproj"],
            ["tests/Autopilot.Cli.Tests/Autopilot.Cli.Tests.csproj"] = ["src/Autopilot.Cli/Autopilot.Cli.csproj", "src/Autopilot.Core/Autopilot.Core.csproj"],
        },
        new HashSet<string>(
        [
            "tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj", "tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj",
            "tests/Autopilot.ClaudeCode.Tests/Autopilot.ClaudeCode.Tests.csproj", "tests/Autopilot.Cli.Tests/Autopilot.Cli.Tests.csproj",
        ]));

    [Fact]
    public void A_change_under_the_ClaudeCode_project_skips_the_Core_and_Web_test_assemblies_and_the_log_says_which_and_why()
    {
        var plan = GateScopeSelector.Select("affected", [Change("src/Autopilot.ClaudeCode/Runner.cs")], SolutionGraph());

        Assert.Equal(
            ["tests/Autopilot.ClaudeCode.Tests/Autopilot.ClaudeCode.Tests.csproj", "tests/Autopilot.Cli.Tests/Autopilot.Cli.Tests.csproj"],
            plan.TestProjects);
        Assert.Equal(["tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj", "tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj"], plan.SkippedTestProjects);
        Assert.Contains("skipped 2: tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj, tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj", plan.Description, StringComparison.Ordinal);
        Assert.Contains("no project reference leads from them to Autopilot.ClaudeCode", plan.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_under_the_Web_project_runs_the_Web_tests_and_what_depends_on_Web_but_not_Core_or_ClaudeCode_tests()
    {
        var plan = GateScopeSelector.Select("affected", [Change("src/Autopilot.Web/Endpoints.cs")], SolutionGraph());

        // Cli references Web, so the Cli tests are reached by the project references and run.
        Assert.Equal(["tests/Autopilot.Cli.Tests/Autopilot.Cli.Tests.csproj", "tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj"], plan.TestProjects);
        Assert.Equal(["tests/Autopilot.ClaudeCode.Tests/Autopilot.ClaudeCode.Tests.csproj", "tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj"], plan.SkippedTestProjects);
    }

    [Fact]
    public void A_change_to_the_shared_Core_project_or_a_build_file_runs_all_and_skips_nothing()
    {
        var core = GateScopeSelector.Select("affected", [Change("src/Autopilot.Core/Facts/GateFactsCollector.cs")], SolutionGraph());
        Assert.Equal(4, core.TestProjects.Count);
        Assert.Empty(core.SkippedTestProjects);
        Assert.DoesNotContain("skipped", core.Description, StringComparison.Ordinal);

        var props = GateScopeSelector.Select("affected", [Change("Directory.Build.props")], SolutionGraph());
        Assert.False(props.IsAffected);
        Assert.Empty(props.SkippedTestProjects);
    }

    [Fact]
    public void Transitive_dependents_are_selected()
    {
        var plan = Select("affected", Change("src/Core/X.cs"));
        Assert.Equal(["tests/Core.Tests/Core.Tests.csproj", "tests/Web.Tests/Web.Tests.csproj"], plan.TestProjects);
    }

    [Fact]
    public void Changed_test_project_runs_itself_only()
    {
        var plan = Select("affected", Change("tests/Web.Tests/FooTests.cs"));
        Assert.Equal(["tests/Web.Tests/Web.Tests.csproj"], plan.TestProjects);
    }

    [Fact]
    public void Deeply_nested_file_maps_to_its_project()
    {
        var plan = Select("affected", Change("src/Util/Sub/Deep/B.cs"));
        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.TestProjects);
    }

    [Theory]
    [InlineData("Autopilot.slnx")]
    [InlineData("Directory.Build.props")]
    [InlineData("src/Directory.Packages.props")]
    [InlineData("build/common.targets")]
    [InlineData("global.json")]
    [InlineData("NOTICE.txt")] // a Markdown file is a doc now and no longer falls back (ADR 0071)
    [InlineData("shared/helper.cs")]
    public void Shared_or_unowned_files_fall_back_to_full(string path)
    {
        var plan = Select("affected", Change("src/Util/A.cs"), Change(path));
        Assert.False(plan.IsAffected);
        Assert.Contains("full by fallback", plan.Description);
        Assert.Contains(path, plan.Description);
    }

    [Fact]
    public void Deleted_project_file_falls_back_to_full()
    {
        Assert.False(Select("affected", Change("src/Util/Util.csproj", FileChangeKind.Deleted)).IsAffected);
    }

    [Fact]
    public void Rename_uses_the_old_path_too()
    {
        var plan = Select("affected", Change("src/Util/B.cs", FileChangeKind.Renamed, "src/Core/A.cs"));
        Assert.Equal(3, plan.TestProjects.Count);
    }

    [Fact]
    public void No_changes_or_no_test_projects_fall_back_to_full()
    {
        Assert.False(GateScopeSelector.Select("affected", [], Graph()).IsAffected);
        var noTests = new ProjectGraph(Graph().References, new HashSet<string>());
        Assert.False(GateScopeSelector.Select("affected", [Change("src/Util/A.cs")], noTests).IsAffected);
    }

    [Fact]
    public void Change_that_no_test_project_depends_on_falls_back_to_full()
    {
        var graph = new ProjectGraph(
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["src/Tool/Tool.csproj"] = [],
                ["tests/T/T.csproj"] = [],
            },
            new HashSet<string>(["tests/T/T.csproj"]));
        var plan = GateScopeSelector.Select("affected", [Change("src/Tool/a.cs")], graph);
        Assert.False(plan.IsAffected);
        Assert.Contains("no test project", plan.Description);
    }

    [Fact]
    public void Test_project_named_after_the_project_is_picked_without_a_reference()
    {
        var graph = new ProjectGraph(
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["src/Tool/Tool.csproj"] = [],
                ["tests/Tool.Tests/Tool.Tests.csproj"] = [],
            },
            new HashSet<string>(["tests/Tool.Tests/Tool.Tests.csproj"]));
        var plan = GateScopeSelector.Select("affected", [Change("src/Tool/a.cs")], graph);
        Assert.True(plan.IsAffected);
        Assert.Equal(["tests/Tool.Tests/Tool.Tests.csproj"], plan.TestProjects);
        Assert.Empty(plan.UncoveredProjects);
    }

    [Fact]
    public void Change_with_no_covering_test_says_no_test_covers_the_project()
    {
        var graph = new ProjectGraph(
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["src/Tool/Tool.csproj"] = [],
                ["src/Util/Util.csproj"] = [],
                ["tests/Util.Tests/Util.Tests.csproj"] = ["src/Util/Util.csproj"],
            },
            new HashSet<string>(["tests/Util.Tests/Util.Tests.csproj"]));
        var plan = GateScopeSelector.Select("affected", [Change("src/Tool/a.cs"), Change("src/Util/b.cs")], graph);
        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.TestProjects);
        Assert.Equal(["src/Tool/Tool.csproj"], plan.UncoveredProjects);
        Assert.Equal("no test covers src/Tool/Tool.csproj", plan.NoTestNote);

        var none = GateScopeSelector.Select("affected", [Change("src/Tool/a.cs")], graph);
        Assert.False(none.IsAffected);
        Assert.Equal(["src/Tool/Tool.csproj"], none.UncoveredProjects);
    }

    [Fact]
    public void Build_coverage_lists_changed_projects_the_configured_build_does_not_build()
    {
        var root = Path.Combine(Path.GetTempPath(), "bc-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "A.sln"), "Project(\"{x}\") = \"A\", \"src/A/A.csproj\", \"{1}\"" + Environment.NewLine + "EndProject");
            var graph = new ProjectGraph(
                new Dictionary<string, IReadOnlyList<string>>
                {
                    ["src/A/A.csproj"] = ["src/Lib/Lib.csproj"],
                    ["src/Lib/Lib.csproj"] = [],
                    ["src/B/B.csproj"] = [],
                },
                new HashSet<string>());
            var changed = new[] { "src/A/A.csproj", "src/Lib/Lib.csproj", "src/B/B.csproj" };
            Assert.Equal(["src/B/B.csproj"], BuildCoverage.Missing("dotnet build A.sln -c Release", root, graph, changed));
            Assert.Equal(["src/B/B.csproj"], BuildCoverage.Missing("dotnet build", root, graph, changed));
            Assert.Empty(BuildCoverage.Missing("npm run build", root, graph, changed));
            Assert.Equal("dotnet build \"src/B/B.csproj\" -c Release", BuildCoverage.BuildCommandFor("dotnet build A.sln -c Release", "src/B/B.csproj"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Docs_only_change_selects_a_build_only_plan_that_runs_no_test_project()
    {
        var plan = Select("affected", Change("docs/GATE.md"), Change("README.md"), Change("docs/img/a.png"), Change("src/Util/notes.md"));
        Assert.True(plan.BuildOnly);
        Assert.Empty(plan.TestProjects);
        Assert.Contains("tests skipped", plan.Description, StringComparison.Ordinal);
        Assert.Contains("only documentation changed", plan.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Docs_files_beside_a_code_file_neither_add_projects_nor_cause_a_full_fallback()
    {
        var plan = Select("affected", Change("docs/GATE.md"), Change("README.md"), Change("src/Util/A.cs"));
        Assert.True(plan.IsAffected);
        Assert.False(plan.BuildOnly);
        Assert.Equal(["tests/Util.Tests/Util.Tests.csproj"], plan.TestProjects);
    }

    [Theory]
    [InlineData("full")]
    [InlineData(null)]
    public void Docs_only_change_with_scope_full_or_unset_still_runs_the_full_suite(string? scope)
    {
        var plan = GateScopeSelector.Select(scope, [Change("docs/GATE.md")], Graph());
        Assert.False(plan.IsAffected);
        Assert.False(plan.BuildOnly);
    }

    [Fact]
    public void Graph_load_reads_references_and_test_projects_from_disk()
    {
        var root = Path.Combine(Path.GetTempPath(), "gss-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src", "A"));
            Directory.CreateDirectory(Path.Combine(root, "tests", "A.Tests"));
            File.WriteAllText(Path.Combine(root, "src", "A", "A.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(root, "tests", "A.Tests", "A.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" />"
                + "<ProjectReference Include=\"..\\..\\src\\A\\A.csproj\" /></ItemGroup></Project>");
            var graph = ProjectGraph.Load(root);
            Assert.Equal(["tests/A.Tests/A.Tests.csproj"], graph.TestProjects);
            Assert.Equal(["src/A/A.csproj"], graph.References["tests/A.Tests/A.Tests.csproj"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Affected_test_command_targets_one_project_without_building_again()
    {
        Assert.Equal("dotnet test \"tests/A/A.csproj\" -c Release --filter \"Category!=E2E\" --no-build",
            GateFactsCollector.AffectedTestCommand("dotnet test \"Autopilot.slnx\" -c Release", "tests/A/A.csproj"));
        Assert.Equal("dotnet test \"tests/A/A.csproj\" --filter \"Category!=E2E\" --no-build",
            GateFactsCollector.AffectedTestCommand("dotnet test", "tests/A/A.csproj"));
        // A filter of the configured command is kept and joined; one that already leaves out E2E is not changed.
        Assert.Equal("dotnet test \"tests/A/A.csproj\" --filter \"(FullyQualifiedName~X)&Category!=E2E\" --no-build",
            GateFactsCollector.AffectedTestCommand("dotnet test --filter FullyQualifiedName~X", "tests/A/A.csproj"));
        Assert.Equal("dotnet test \"tests/A/A.csproj\" --filter \"Category!=E2E\" --no-build",
            GateFactsCollector.AffectedTestCommand("dotnet test \"Autopilot.slnx\" --filter \"Category!=E2E\"", "tests/A/A.csproj"));
    }

    [Fact]
    public async Task Final_pr_and_post_merge_check_run_the_full_commands_whatever_gate_scope_says()
    {
        var folder = Path.Combine(Path.GetTempPath(), "gss-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var config = new AutopilotConfig
            {
                Gate = new GateConfig { Scope = "affected" },
                Commands = new CommandsConfig { Build = "echo build>> ran.txt", Test = "echo test>> ran.txt" },
            };
            var (ok, message) = await IntegrationService.BuildAndTestAsync(config, folder, CancellationToken.None);
            Assert.True(ok, message);
            var lines = (await File.ReadAllLinesAsync(Path.Combine(folder, "ran.txt"))).Select(l => l.Trim()).ToArray();
            Assert.Equal(["build", "test"], lines);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
