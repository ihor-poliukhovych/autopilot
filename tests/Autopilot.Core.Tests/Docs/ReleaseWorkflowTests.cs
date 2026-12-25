using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Docs;

/// <summary>ADR 0266: once a day the full test suite runs on main, and only a commit that passed it is published.</summary>
[Trait("Category", "Convention")]
public sealed class ReleaseWorkflowTests
{
    [Fact]
    public void A_pull_request_builds_on_windows_and_linux_and_runs_the_fast_tests_on_linux()
    {
        var workflow = Workflow("build.yml");
        var build = Job(workflow, "build");

        Assert.Contains("\n  pull_request:\n", workflow, StringComparison.Ordinal);
        Assert.Contains("        os: [windows-latest, ubuntu-latest]\n", build, StringComparison.Ordinal);
        Assert.Contains("    name: ${{ matrix.os }}\n", build, StringComparison.Ordinal);
        Assert.Contains("        if: matrix.os == 'ubuntu-latest'\n        run: dotnet test Autopilot.slnx --configuration Release --no-build --filter \"Category!=E2E\"", build, StringComparison.Ordinal);
    }

    [Fact]
    public void A_push_to_main_publishes_nothing()
    {
        var release = Workflow("release.yml");
        var triggers = release[release.IndexOf("\non:\n", StringComparison.Ordinal)..release.IndexOf("\npermissions:\n", StringComparison.Ordinal)];

        Assert.DoesNotContain("branches", triggers, StringComparison.Ordinal);
        Assert.Contains("  push:\n    tags: [\"v*.*.*\"]\n", triggers, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request", triggers, StringComparison.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(RepositoryRoot(), ".github", "workflows")))
        {
            if (Path.GetFileName(file) != "release.yml")
            {
                Assert.DoesNotContain("nuget push", File.ReadAllText(file), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void The_daily_run_tests_everything_on_all_three_systems()
    {
        var release = Workflow("release.yml");
        var test = Job(release, "test");

        Assert.Single(Regex.Matches(release, "- cron: \"\\d+ \\d+ \\* \\* \\*\""));
        Assert.Contains("\n  workflow_dispatch:\n", release, StringComparison.Ordinal);
        Assert.Contains("        os: [windows-latest, ubuntu-latest, macos-latest]\n", test, StringComparison.Ordinal);
        Assert.Contains("        run: dotnet test Autopilot.slnx --configuration Release --no-build ", test, StringComparison.Ordinal);
        Assert.DoesNotContain("--filter", release, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error", release, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("^    if:", RegexOptions.Multiline), test);
    }

    [Fact]
    public void Only_the_tested_commit_is_published_and_only_when_every_test_job_was_green()
    {
        var release = Job(Workflow("release.yml"), "release");

        Assert.Contains("    needs: test\n", release, StringComparison.Ordinal);
        // A status function (always, failure, cancelled) would let the job run after a red test job.
        Assert.Contains("    if: github.ref == 'refs/heads/main' || startsWith(github.ref, 'refs/tags/v')\n", release, StringComparison.Ordinal);
        Assert.Contains("          ref: ${{ github.sha }}", release, StringComparison.Ordinal);
        Assert.Contains("released=$(git tag --list 'v[0-9]*' --contains \"$GITHUB_SHA\")", release, StringComparison.Ordinal);
        Assert.Contains("      id-token: write", release, StringComparison.Ordinal);
        Assert.Contains("dotnet nuget push", release, StringComparison.Ordinal);
    }

    [Fact]
    public void A_red_run_opens_or_updates_an_urgent_bug_with_the_failing_tests_of_every_system()
    {
        var report = Job(Workflow("release.yml"), "report");

        Assert.Contains("    needs: test\n", report, StringComparison.Ordinal);
        Assert.Contains("    if: always() && ", report, StringComparison.Ordinal);
        Assert.Contains("gh issue create --title \"Nightly tests are red on main\" --label bug --label tests-red --label urgent ", report, StringComparison.Ordinal);
        Assert.Contains("gh issue edit \"$open_issue\" --add-label bug --add-label urgent", report, StringComparison.Ordinal);
        Assert.Contains("for os in windows-latest ubuntu-latest macos-latest; do", report, StringComparison.Ordinal);
        foreach (var filter in new[] { "failed-test-jobs.jq", "passed-test-jobs-count.jq" })
        {
            Assert.Contains("(windows|ubuntu|macos)", File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "ci", filter)), StringComparison.Ordinal);
        }
    }

    private static string Workflow(string name) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", name)).ReplaceLineEndings("\n");

    /// <summary>The text of one job: from its key to the next job, comments between them left out.</summary>
    private static string Job(string workflow, string id)
    {
        var lines = workflow.Split('\n');
        var start = Array.IndexOf(lines, $"  {id}:");

        Assert.True(start >= 0, $"The workflow has no job '{id}'.");
        return string.Join('\n', lines.Skip(start).TakeWhile((l, i) => i == 0 || l.Length == 0 || l.StartsWith("    ", StringComparison.Ordinal))) + "\n";
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Autopilot.slnx was not found above the test folder.");
    }
}
