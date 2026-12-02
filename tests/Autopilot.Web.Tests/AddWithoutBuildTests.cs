using System.Net;
using System.Text.Json;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.Web;

namespace Autopilot.Web.Tests;

/// <summary>Task 644: a new or empty repository is added after the explicit choice 'Add without a passing build and test'.</summary>
public sealed class AddWithoutBuildTests
{
    private static object Draft(UiFixture ui, bool choice, string build = "make", string test = "make test") => new
    {
        key = "demo",
        displayName = "Demo",
        repositoryFolder = ui.RepoFolder,
        baseBranch = "main",
        buildCommand = build,
        testCommand = test,
        writablePaths = new[] { "src/**" },
        riskPaths = new[] { "**/*.csproj" },
        taskSource = "local",
        ado = new { },
        addWithoutBuild = choice,
    };

    private static void BuildFails(UiFixture ui)
    {
        var defaults = ui.Checker.Lines;
        ui.Checker.Lines = r => [.. defaults(r).Select(l => l.Name is "build command" or "test command" && !r.SkipBuild ? l with { Status = CheckLine.Fail, Detail = "failed" } : l)];
    }

    [Fact]
    public async Task Without_the_choice_a_failing_build_and_test_refuses_the_project()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        BuildFails(ui);

        var (status, _) = await ui.PostAsync("/api/projects", Draft(ui, choice: false));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Null(new ProjectRegistry(ui.Workspace).Get("demo"));
    }

    [Fact]
    public async Task With_the_choice_the_project_is_added_and_gets_the_setup_task_once()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        BuildFails(ui);

        var (status, _) = await ui.PostAsync("/api/projects", Draft(ui, choice: true));

        Assert.Equal(HttpStatusCode.Created, status);
        var project = new ProjectRegistry(ui.Workspace).Get("demo")!;
        var tasks = new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true);
        var setup = Assert.Single(tasks);
        Assert.Equal(SetupWarning.TaskTitle, setup.Title);
        Assert.Equal(setup.Number, SetupWarning.TaskOf(project));
        Assert.Contains("added without a passing build and test", setup.Body, StringComparison.Ordinal);
        var (_, warning) = await ui.GetAsync("/api/projects/demo/setup-warning");
        Assert.True(warning.GetProperty("on").GetBoolean());
        Assert.Equal(setup.Number, warning.GetProperty("task").GetInt32());
    }

    [Fact]
    public async Task Empty_commands_get_a_placeholder_that_fails_so_the_gate_never_passes_by_accident()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };

        var (status, body) = await ui.PostAsync("/api/projects", Draft(ui, choice: true, build: string.Empty, test: string.Empty));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(SetupService.NotSetUpCommand, body.GetProperty("buildCommand").GetString());
        Assert.Equal(SetupService.NotSetUpCommand, body.GetProperty("testCommand").GetString());
    }

    [Fact]
    public async Task A_project_added_with_a_passing_build_has_no_warning_and_no_task()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };

        var (status, _) = await ui.PostAsync("/api/projects", Draft(ui, choice: false));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Empty(new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true));
        var (_, warning) = await ui.GetAsync("/api/projects/demo/setup-warning");
        Assert.False(warning.GetProperty("on").GetBoolean());
    }

    [Fact]
    public async Task Turning_the_warning_off_ends_it()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        BuildFails(ui);
        await ui.PostAsync("/api/projects", Draft(ui, choice: true));

        var (status, off) = await ui.PostAsync("/api/projects/demo/setup-warning/off", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(off.GetProperty("on").GetBoolean());
        Assert.Null(SetupWarning.TaskOf(new ProjectRegistry(ui.Workspace).Get("demo")!));
    }

    [Fact]
    public async Task The_clone_endpoint_refuses_other_URLs_and_a_non_empty_target()
    {
        await using var ui = new UiFixture();
        var parent = Path.Combine(Path.GetTempPath(), "ap-clone-web-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(parent, "repo"));
        File.WriteAllText(Path.Combine(parent, "repo", "x.txt"), "x");
        try
        {
            var (http, httpBody) = await ui.PostAsync("/api/wizard/clone", new { url = "http://example.com/o/repo.git", parent });
            var (nonEmpty, nonEmptyBody) = await ui.PostAsync("/api/wizard/clone", new { url = "https://example.com/o/repo.git", parent });

            Assert.Equal(HttpStatusCode.BadRequest, http);
            Assert.Contains("Only https and ssh", httpBody.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.BadRequest, nonEmpty);
            Assert.Contains("is not empty", nonEmptyBody.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }
}
