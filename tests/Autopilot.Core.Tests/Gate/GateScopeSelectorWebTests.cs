using Autopilot.Core.Facts;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

/// <summary>ADR 0267: with gate.scope "ci", a changed web file or script harness runs the tests of the site only.</summary>
public sealed class GateScopeSelectorWebTests
{
    private const string Core = "tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj";
    private const string Web = "tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj";
    private const string Cli = "tests/Autopilot.Cli.Tests/Autopilot.Cli.Tests.csproj";
    private const string Diagnostics = "tests/Autopilot.Diagnostics.Tests/Autopilot.Diagnostics.Tests.csproj";
    private const string AzureDevOps = "tests/Autopilot.AzureDevOps.Tests/Autopilot.AzureDevOps.Tests.csproj";

    private static string Src(string name) => $"src/Autopilot.{name}/Autopilot.{name}.csproj";

    private static ProjectGraph Graph() => new(
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [Src("Core")] = [],
            [Src("Web")] = [Src("Core")],
            [Src("AzureDevOps")] = [Src("Core")],
            [Src("Diagnostics")] = [Src("Core")],
            [Src("Cli")] = [Src("Core"), Src("Web"), Src("AzureDevOps"), Src("Diagnostics")],
            [Core] = [Src("Core")],
            [Web] = [Src("Web")],
            [Cli] = [Src("Cli")],
            [Diagnostics] = [Src("Cli"), Src("Diagnostics")],
            [AzureDevOps] = [Src("AzureDevOps")],
        },
        new HashSet<string>([Core, Web, Cli, Diagnostics, AzureDevOps]));

    private static TestSource Test(string project, string name, string body = "") =>
        new($"tests/Autopilot.{project}.Tests/{name}.cs", $"namespace {project}N;\npublic class {name}\n{{\n    {body}\n    [Fact] public void A() {{ }}\n}}\n");

    private static TestSource Helper(string name, string body) =>
        new($"tests/Autopilot.Web.Tests/{name}.cs", $"namespace WebN;\ninternal static class {name}\n{{\n    {body}\n}}\n");

    private static readonly Dictionary<string, TestSource[]> Sources = new()
    {
        [Web] =
        [
            Test("Web", "PoolPageTests", "const string Js = \"js/pool.js\";"),
            Test("Web", "PoolStatusTests", "const string Js = \"js/poolstatus.js\";"),
            Test("Web", "PoolQueueTests", "const string H = \"pool-queue-harness.mjs\";"),
            Helper("TasksHarness", "public const string Run = \"tasks-harness.mjs\";"),
            Test("Web", "TaskListTests", "string H = TasksHarness.Run;"),
            Test("Web", "StyleTests", "const string Css = \"app.css\";"),
            Test("Web", "EveryScriptTests", "string[] All() => Directory.GetFiles(Path.Combine(\"wwwroot\", \"js\"), \"*.js\");"),
            Test("Web", "PoolApiTests", "// app.js is only an example here"),
        ],
        [Core] = [Test("Core", "PoolSelfCheckTests", "PoolSelfCheck c;"), Test("Core", "OverlapTests", "const string P = \"wwwroot/app.css\";")],
        [Cli] = [Test("Cli", "VocabularyTests", "const string P = \"app.js\";"), Test("Cli", "OtherTests")],
        [Diagnostics] = [Test("Diagnostics", "DiagTests")],
        [AzureDevOps] = [Test("AzureDevOps", "AdoTests")],
    };

    private static readonly Dictionary<string, TestSource[]> Scripts = new()
    {
        [Src("Web")] =
        [
            new("src/Autopilot.Web/wwwroot/app.css", ".a { }"),
            new("src/Autopilot.Web/wwwroot/js/app.js", "import './pool.js'; import './tasks.js'; import './lonely.js';"),
            new("src/Autopilot.Web/wwwroot/js/pool.js", "import { line } from './poolstatus.js';"),
            new("src/Autopilot.Web/wwwroot/js/poolstatus.js", "export const line = 1;"),
            new("src/Autopilot.Web/wwwroot/js/tasks.js", "export const t = 1;"),
            new("src/Autopilot.Web/wwwroot/js/lonely.js", "export const l = 1;"),
        ],
        [Web] =
        [
            new("tests/Autopilot.Web.Tests/js/fakedom.mjs", "export class FakeNode { }"),
            new("tests/Autopilot.Web.Tests/js/pool-queue-harness.mjs", "import './fakedom.mjs'; await load('pool.js');"),
            new("tests/Autopilot.Web.Tests/js/tasks-harness.mjs", "await import(new URL('tasks.js', base).href);"),
        ],
    };

    private static FileChange Change(string path) => new(path, FileChangeKind.Modified, 1, 0, null);

    private static FileChange Js(string name) => Change($"src/Autopilot.Web/wwwroot/js/{name}");

    private static FileChange Css() => Change("src/Autopilot.Web/wwwroot/app.css");

    private static TestPlan Select(params FileChange[] changes) => GateScopeSelector.Select("ci", changes, Graph(),
        testSources: p => Sources[p], scriptSources: p => Scripts.GetValueOrDefault(p, []));

    private static string[] Classes(TestPlan plan, string project) =>
        [.. plan.TestFilters[project].Split('|').Select(f => f["FullyQualifiedName~".Length..].TrimEnd('.').Split('.')[1]).Order(StringComparer.Ordinal)];

    [Fact]
    public void A_style_sheet_alone_runs_only_the_classes_of_the_site_that_read_it()
    {
        var plan = Select(Css());

        Assert.Equal([Web], plan.TestProjects);
        Assert.Equal(["EveryScriptTests", "StyleTests"], Classes(plan, Web));
        Assert.Contains(Cli, plan.SkippedTestProjects);
        Assert.Contains(Core, plan.SkippedTestProjects);
    }

    [Fact]
    public void A_script_and_a_Core_class_changed_together_keep_the_class_filter_of_Core_Tests()
    {
        var plan = Select(Js("tasks.js"), Change("src/Autopilot.Core/Pool/PoolSelfCheck.cs"));

        Assert.Equal(["PoolSelfCheckTests"], Classes(plan, Core));
        // The harness helper stands for tasks.js, so the classes that use the helper run; app.js imports tasks.js.
        Assert.Equal(["EveryScriptTests", "TaskListTests"], Classes(plan, Web));
        Assert.Equal(["VocabularyTests"], Classes(plan, Cli));
        Assert.DoesNotContain(Diagnostics, plan.TestProjects);
        Assert.DoesNotContain(AzureDevOps, plan.TestProjects);
    }

    [Fact]
    public void A_module_runs_the_classes_of_the_modules_and_harnesses_that_import_it()
    {
        var plan = Select(Js("poolstatus.js"));

        Assert.Equal(["EveryScriptTests", "PoolPageTests", "PoolQueueTests", "PoolStatusTests"], Classes(plan, Web));
    }

    [Fact]
    public void A_script_that_no_test_class_names_runs_the_whole_Web_tests_and_the_line_says_why()
    {
        var plan = Select(Js("lonely.js"));

        Assert.False(plan.TestFilters.ContainsKey(Web));
        Assert.Contains($"{Web}: all tests (no test class names src/Autopilot.Web/wwwroot/js/lonely.js)", plan.Description, StringComparison.Ordinal);
        Assert.Equal([Cli, Web], plan.TestProjects); // Cli names app.js, which imports the module
    }

    [Fact]
    public void A_harness_runs_the_classes_that_load_it_and_a_fixture_the_classes_of_the_harnesses_that_import_it()
    {
        foreach (var name in new[] { "pool-queue-harness.mjs", "fakedom.mjs" })
        {
            var plan = Select(Change("tests/Autopilot.Web.Tests/js/" + name));

            Assert.Equal([Web], plan.TestProjects);
            Assert.Equal(["PoolQueueTests"], Classes(plan, Web));
        }

        var unnamed = Select(Change("tests/Autopilot.Web.Tests/js/page-env.mjs"));
        Assert.Equal([Web], unnamed.TestProjects);
        Assert.Empty(unnamed.TestFilters);
    }

    [Theory]
    [InlineData("src/Autopilot.Web/Autopilot.Web.csproj")]
    [InlineData("src/Autopilot.Web/appsettings.json")]
    [InlineData("src/Autopilot.Web/wwwroot/favicon.svg")]
    [InlineData("src/Autopilot.Web/Templates/page.js")]
    public void Every_other_file_that_is_not_CSharp_still_runs_every_affected_project_whole(string path)
    {
        var plan = Select(Js("pool.js"), Change(path));

        Assert.Equal([Cli, Diagnostics, Web], plan.TestProjects);
        Assert.Empty(plan.TestFilters);
        Assert.Contains($"{Cli}: all tests ({path} is not a C# source)", plan.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Scripts_that_cannot_be_read_leave_every_affected_project_whole()
    {
        var plan = GateScopeSelector.Select("ci", [Css()], Graph(), testSources: p => Sources[p], scriptSources: _ => null);

        Assert.Equal([Cli, Diagnostics, Web], plan.TestProjects);
        Assert.Empty(plan.TestFilters);
    }

    [Fact]
    public void Scope_affected_runs_the_same_projects_as_before()
    {
        var plan = GateScopeSelector.Select("affected", [Css()], Graph(), testSources: p => Sources[p], scriptSources: p => Scripts.GetValueOrDefault(p, []));

        Assert.Equal([Cli, Diagnostics, Web], plan.TestProjects);
        Assert.Empty(plan.TestFilters);
    }

    [Fact]
    public void A_filter_too_long_for_a_command_line_runs_the_project_whole()
    {
        var many = Enumerable.Range(0, 200).Select(i => Test("Web", $"StyleSheetRuleNumber{i}Tests", "const string Css = \"app.css\";")).ToArray();

        var plan = GateScopeSelector.Select("ci", [Css()], Graph(), testSources: p => p == Web ? many : Sources[p], scriptSources: p => Scripts.GetValueOrDefault(p, []));

        Assert.False(plan.TestFilters.ContainsKey(Web));
        Assert.Contains("too long for a command line", plan.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void The_base_result_of_a_narrow_web_run_never_serves_the_whole_plan()
    {
        var narrow = BaseCoverage.PartsOf("dotnet test", Select(Css()));
        var whole = BaseCoverage.PartsOf("dotnet test", GateScopeSelector.Select("affected", [Css()], Graph()));
        var stored = narrow.Select(part => new StoredRun(part, true, 1, 1, 0, 0, DateTimeOffset.UnixEpoch)
        {
            Tests = [new CachedTest("A.B", "A.B", part.Project)],
        }).ToList();

        Assert.NotEqual(whole, narrow);
        Assert.All(whole, need => Assert.All(stored, run => Assert.Null(BaseCoverage.Cover(run, need))));
        Assert.All(BaseCoverage.PartsOf("dotnet test", null), need => Assert.All(stored, run => Assert.Null(BaseCoverage.Cover(run, need))));
    }

    // The two tasks of issue 940.
    [Fact]
    public void Issue_940_a_style_sheet_and_two_modules_of_the_Pool_page_run_no_whole_project()
    {
        var plan = Select(Css(), Js("pool.js"), Js("poolstatus.js"));

        Assert.Equal([Cli, Web], plan.TestProjects);
        Assert.Equal(["EveryScriptTests", "PoolPageTests", "PoolQueueTests", "PoolStatusTests", "StyleTests"], Classes(plan, Web));
        Assert.Equal(["VocabularyTests"], Classes(plan, Cli));
    }

    [Fact]
    public void Issue_940_a_Core_class_and_a_module_run_each_project_with_a_filter()
    {
        var plan = Select(Change("src/Autopilot.Core/Pool/PoolSelfCheck.cs"), Js("pool.js"));

        Assert.Equal([Cli, Core, Web], plan.TestProjects);
        Assert.Equal(["PoolSelfCheckTests"], Classes(plan, Core));
        Assert.Equal(["EveryScriptTests", "PoolPageTests", "PoolQueueTests"], Classes(plan, Web));
        Assert.Equal(["VocabularyTests"], Classes(plan, Cli));
    }
}
