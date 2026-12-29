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

    /// <summary>What the report job does with each result is in <see cref="ReleaseReportTests"/>.</summary>
    [Fact]
    public void The_report_job_runs_after_every_test_and_release_result_and_alone_writes_issues()
    {
        var workflow = Workflow("release.yml");
        var report = Job(workflow, "report");

        Assert.Contains("    needs: [test, release]\n", report, StringComparison.Ordinal);
        Assert.Contains("    if: always() && (github.ref == 'refs/heads/main' || startsWith(github.ref, 'refs/tags/v'))\n", report, StringComparison.Ordinal);
        Assert.Contains("          PUBLISH: ${{ needs.release.outputs.publish }}\n", report, StringComparison.Ordinal);
        Assert.Contains("        run: node .github/ci/report-release.js\n", report, StringComparison.Ordinal);
        Assert.Contains("      publish: ${{ steps.version.outputs.publish }}", Job(workflow, "release"), StringComparison.Ordinal);
        // The script finds the jobs by these names.
        Assert.Contains("    name: test (${{ matrix.os }})\n", Job(workflow, "test"), StringComparison.Ordinal);
        Assert.Contains("    name: Pack, push and release\n", Job(workflow, "release"), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(workflow, "issues: write"));
        Assert.Contains("      issues: write", report, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token", report, StringComparison.Ordinal);
        Assert.DoesNotContain("contents: write", report, StringComparison.Ordinal);
    }

    /// <summary>ADR 0294; when the gate says yes is in <see cref="ReleaseMacOsGateTests"/>.</summary>
    [Fact]
    public void A_release_without_macos_needs_the_gate_of_a_scheduled_run_on_main_and_says_it()
    {
        var workflow = Workflow("release.yml");
        var gate = Job(workflow, "macos-gate");
        var release = Job(workflow, "release-without-macos");

        Assert.Contains("    if: ${{ !cancelled() && github.ref == 'refs/heads/main' && github.event_name == 'schedule' && needs.test.result != 'success' }}\n", gate, StringComparison.Ordinal);
        Assert.Contains("        run: node .github/ci/macos-gate.js\n", gate, StringComparison.Ordinal);
        Assert.DoesNotContain(": write", gate, StringComparison.Ordinal);
        Assert.Contains("    needs: [test, macos-gate]\n", release, StringComparison.Ordinal);
        Assert.Contains("    if: ${{ !cancelled() && github.run_attempt == 1 && needs.macos-gate.outputs.allowed == 'true' }}\n", release, StringComparison.Ordinal);
        Assert.Contains("      NOT_TESTED_ON_MACOS: \"true\"\n", release, StringComparison.Ordinal);
        Assert.Contains("      group: release ", release, StringComparison.Ordinal);
        // The same steps as a full release, written once.
        Assert.Contains("    steps: &publish\n", Job(workflow, "release"), StringComparison.Ordinal);
        Assert.Contains("    steps: *publish\n", release, StringComparison.Ordinal);
        Assert.Contains("**Not tested on macOS.**", Job(workflow, "release"), StringComparison.Ordinal);
        Assert.DoesNotContain("secrets.", workflow, StringComparison.Ordinal);
    }

    /// <summary>ADR 0318; when the script restarts is in <see cref="ReleaseRestartTests"/>.</summary>
    [Fact]
    public void Only_the_restart_job_may_write_actions_and_it_runs_only_after_a_scheduled_release_run()
    {
        var restart = Workflow("restart-macos.yml");
        var job = Job(restart, "restart");

        foreach (var file in Directory.GetFiles(Path.Combine(RepositoryRoot(), ".github", "workflows")))
        {
            var name = Path.GetFileName(file);
            Assert.Equal(name == "restart-macos.yml" ? 1 : 0, Regex.Matches(Workflow(name), "actions: write|write-all").Count);
            // One direction only: no workflow listens to the restart one, and only it listens to another.
            Assert.Equal(name == "restart-macos.yml", Workflow(name).Contains("workflow_run:", StringComparison.Ordinal));
        }

        Assert.Contains("\non:\n  workflow_run:\n    workflows: [Release]\n    types: [completed]\n    branches: [main]\npermissions: {}\njobs:\n", restart, StringComparison.Ordinal);
        Assert.StartsWith("name: Release\n", Workflow("release.yml"), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(restart, "^  [a-z-]+:\n    name:", RegexOptions.Multiline));
        Assert.Contains("""
                if: >-
                  github.event.workflow_run.event == 'schedule' &&
                  github.event.workflow_run.head_branch == github.event.repository.default_branch &&
                  github.event.workflow_run.head_repository.full_name == github.repository &&
                  github.event.workflow_run.conclusion == 'failure' &&
                  github.event.workflow_run.run_attempt <= 2
            """.ReplaceLineEndings("\n") + "\n", job, StringComparison.Ordinal);
        Assert.Contains("""
                permissions:
                  contents: read # the script
                  actions: write # start the job again; no other job of any workflow has this
                  checks: read # the annotation of a job, which says that the machine was missing or lost
                steps:
                  - uses: actions/checkout@v5
                    with:
                      sparse-checkout: .github/ci
                      persist-credentials: false
                  - name: Decide and restart
            """.ReplaceLineEndings("\n") + "\n", job, StringComparison.Ordinal);
        // The default branch is checked out (no `ref`), and the one command is the script: no event text in a shell.
        Assert.DoesNotContain("ref:", job, StringComparison.Ordinal);
        Assert.Equal("        run: node .github/ci/restart-macos.js", Assert.Single(job.Split('\n'), l => l.Contains("run:", StringComparison.Ordinal)));
        Assert.Single(Regex.Matches(job, "uses:"));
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
