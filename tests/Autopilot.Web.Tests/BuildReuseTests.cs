using System.Net;
using System.Text.Json;
using Autopilot.Web;

namespace Autopilot.Web.Tests;

/// <summary>The server reuses the last passed build and test result while nothing it depends on has changed (task 612).</summary>
public sealed class BuildReuseTests
{
    private static int Runs(UiFixture ui) => ui.Checker.Requests.Count(r => !r.SkipBuild);

    private static object Draft(UiFixture ui, string build = "make", string test = "make test", string? folder = null, string branch = "main") => new
    {
        key = "demo",
        displayName = "Demo",
        repositoryFolder = folder ?? ui.RepoFolder,
        baseBranch = branch,
        buildCommand = build,
        testCommand = test,
        writablePaths = new[] { "src/**" },
        riskPaths = new[] { "**/*.csproj" },
        taskSource = "local",
        ado = new { },
    };

    private static async Task<JsonElement> CheckAsync(UiFixture ui, int step, object? draft, object? extra = null)
    {
        var body = extra ?? new { step, draft };
        var (status, result) = await ui.PostAsync("/api/wizard/check", body);
        Assert.Equal(HttpStatusCode.OK, status);
        return result;
    }

    [Fact]
    public async Task The_review_page_check_and_Add_run_the_build_and_tests_once()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        var first = await CheckAsync(ui, 6, Draft(ui));
        Assert.True(first.GetProperty("passed").GetBoolean());
        Assert.False(first.GetProperty("reused").GetBoolean());

        var again = await CheckAsync(ui, 6, Draft(ui));
        Assert.True(again.GetProperty("passed").GetBoolean());
        Assert.True(again.GetProperty("reused").GetBoolean());
        var (status, _) = await ui.PostAsync("/api/projects", Draft(ui));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(1, Runs(ui));
    }

    [Fact]
    public async Task Step_by_step_step_2_summary_and_Add_run_the_build_and_tests_once()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        await CheckAsync(ui, 2, Draft(ui));
        var summary = await CheckAsync(ui, 6, Draft(ui));
        var (status, _) = await ui.PostAsync("/api/projects", Draft(ui));

        Assert.True(summary.GetProperty("reused").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(1, Runs(ui));
    }

    [Fact]
    public async Task A_reused_result_still_shows_the_build_and_test_lines_as_passed_and_says_so()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        await CheckAsync(ui, 2, Draft(ui));
        var again = await CheckAsync(ui, 2, Draft(ui));

        var build = again.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "build command");
        Assert.Equal("ok", build.GetProperty("status").GetString());
        Assert.Contains("reused", build.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_the_checks_again_runs_for_real()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        await CheckAsync(ui, 6, Draft(ui));
        var forced = await CheckAsync(ui, 6, null, new { step = 6, draft = Draft(ui), force = true });

        Assert.False(forced.GetProperty("reused").GetBoolean());
        Assert.Equal(2, Runs(ui));
    }

    public static TheoryData<string> Changes => new() { "build", "test", "folder", "branch", "commit" };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_changed_value_or_a_new_commit_runs_the_build_and_tests_again(string change)
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        var other = Path.Combine(Path.GetDirectoryName(ui.RepoFolder)!, "other");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        await CheckAsync(ui, 6, Draft(ui));

        var draft = change switch
        {
            "build" => Draft(ui, build: "make all"),
            "test" => Draft(ui, test: "make test-all"),
            "folder" => Draft(ui, folder: other),
            "branch" => Draft(ui, branch: "develop"),
            _ => Draft(ui),
        };
        if (change == "commit")
        {
            ui.BaseCommit = "c2";
        }

        var result = await CheckAsync(ui, 6, draft);

        Assert.False(result.GetProperty("reused").GetBoolean());
        Assert.Equal(2, Runs(ui));
    }

    [Fact]
    public async Task A_failed_build_or_test_is_never_reused()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        ui.Checker.Lines = r =>
        [
            new CheckLine(CheckLine.Ok, "git repository", r.RepositoryFolder),
            new CheckLine(CheckLine.Ok, "base branch", "main (abc123)"),
            new CheckLine(CheckLine.Ok, "config", "ok"),
            new CheckLine(CheckLine.Ok, "build command", "make"),
            new CheckLine(r.SkipBuild ? CheckLine.Skip : CheckLine.Fail, "test command", "2 failed"),
        ];
        var first = await CheckAsync(ui, 2, Draft(ui));
        var second = await CheckAsync(ui, 2, Draft(ui));

        Assert.False(first.GetProperty("passed").GetBoolean());
        Assert.False(second.GetProperty("passed").GetBoolean());
        Assert.False(second.GetProperty("reused").GetBoolean());
        Assert.Equal(2, Runs(ui));
    }

    [Fact]
    public async Task A_pass_after_a_failure_is_reused_but_the_failure_before_it_is_not()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        var defaults = ui.Checker.Lines;
        ui.Checker.Lines = r => [.. defaults(r).Select(l => l.Name == "test command" && !r.SkipBuild ? l with { Status = CheckLine.Fail } : l)];
        await CheckAsync(ui, 2, Draft(ui));
        ui.Checker.Lines = defaults;
        var passed = await CheckAsync(ui, 2, Draft(ui));
        var reused = await CheckAsync(ui, 2, Draft(ui));

        Assert.False(passed.GetProperty("reused").GetBoolean());
        Assert.True(reused.GetProperty("reused").GetBoolean());
        Assert.Equal(2, Runs(ui));
    }

    [Fact]
    public async Task A_result_or_flag_sent_by_the_browser_is_ignored()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        var forged = new
        {
            step = 6,
            draft = Draft(ui),
            reused = true,
            passed = true,
            checks = new[] { new { status = "ok", name = "build command", detail = "forged" } },
        };
        var result = await CheckAsync(ui, 6, null, forged);

        Assert.False(result.GetProperty("reused").GetBoolean());
        Assert.Equal(1, Runs(ui));
        Assert.DoesNotContain("forged", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_is_reused_when_the_base_commit_is_unknown()
    {
        await using var ui = new UiFixture();
        await CheckAsync(ui, 6, Draft(ui));
        var again = await CheckAsync(ui, 6, Draft(ui));

        Assert.False(again.GetProperty("reused").GetBoolean());
        Assert.Equal(2, Runs(ui));
    }
}
