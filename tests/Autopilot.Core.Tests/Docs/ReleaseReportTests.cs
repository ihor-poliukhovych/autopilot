using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autopilot.Core.Tests.Docs;

/// <summary>
/// ADR 0266: the report script of release.yml (.github/ci/report-release.js), run in Node with a fake `gh` that answers
/// from a scenario and records what the script asked it to write. When Node is not installed each test returns without
/// asserting; in CI it fails.
/// </summary>
[Trait("Category", "Convention")]
public sealed class ReleaseReportTests : IDisposable
{
    private const string FakeGh = """
        const fs = require("fs");
        const args = process.argv.slice(2);
        const scenario = JSON.parse(fs.readFileSync(process.env.SCENARIO, "utf8"));
        const after = (flag) => args[args.indexOf(flag) + 1];
        const answer = (value) => process.stdout.write(JSON.stringify(value));
        if (args[0] === "api" && args[1].includes("/jobs")) answer({ jobs: scenario.jobs });
        else if (args[0] === "api" && args[1].includes("/attempts/")) {
          const actor = (scenario.actors || {})[args[1].split("/attempts/")[1]];
          if (!actor) process.exit(1);
          answer({ triggering_actor: { login: actor } });
        }
        else if (args[0] === "api" && args[1] === "graphql") answer({ data: { repository: { issue: scenario.issue } } });
        else if (args[0] === "api" && after("--jq") === ".status") console.log(scenario.compare[args[1].split("/compare/")[1].split("...")[0]]);
        else if (args[0] === "issue" && args[1] === "list") answer((scenario.open[after("--label")] || []).map((number) => ({ number })));
        else if (args[0] !== "label") {
          const body = args.includes("--body-file") ? "\n" + fs.readFileSync(after("--body-file"), "utf8") : "";
          fs.appendFileSync(process.env.CALLS, JSON.stringify(args.join(" ") + body) + "\n");
          if (args[1] === "create") process.stdout.write("https://github.com/o/r/issues/99\n");
        }
        """;

    private const string Publish = "Pack, push and release";
    private readonly string _folder = Directory.CreateTempSubdirectory("release-report-").FullName;

    [Fact]
    public void A_failed_test_job_opens_the_tests_red_issue_with_the_failing_tests()
    {
        var trx = Path.Combine(_folder, "results", "test-results-macos-latest");
        Directory.CreateDirectory(trx);
        File.WriteAllText(Path.Combine(trx, "results.trx"),
            """<TestRun><UnitTestResult testName="Ns.Fails(a: &quot;@x&quot;)" outcome="Failed" /><UnitTestResult testName="Ns.Passes" outcome="Passed" /></TestRun>""");

        if (Run(Jobs(macos: "failure", release: "skipped")) is not { } calls) return;

        var create = Assert.Single(calls);
        Assert.StartsWith("issue create --title Nightly tests are red on main --label bug --label tests-red --label urgent ", create, StringComparison.Ordinal);
        Assert.Contains("- test (macos-latest)", create, StringComparison.Ordinal);
        Assert.Contains("```text\n- Ns.Fails(a: \"@x\")\n```", create, StringComparison.Ordinal);
        Assert.DoesNotContain("Ns.Passes", create, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_publish_has_its_own_issue_and_is_not_called_red_tests()
    {
        if (Run(Jobs(release: "failure"), publish: "true") is not { } calls) return;

        // Green tests do not close anything here: no tests-red issue is open.
        var create = Assert.Single(calls);
        Assert.StartsWith("issue create --title The daily release failed to publish --label bug --label publish-failed --label urgent ", create, StringComparison.Ordinal);
        Assert.Contains("- Push to NuGet.org", create, StringComparison.Ordinal);
        Assert.DoesNotContain("tests-red", create, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cancelled", "skipped")]
    [InlineData("timed_out", "skipped")]
    [InlineData("success", "cancelled")]
    [InlineData("success", "skipped")]
    public void A_job_that_did_not_finish_is_reported_as_cancelled(string windows, string release)
    {
        if (Run(Jobs(windows: windows, release: release)) is not { } calls) return;

        var create = Assert.Single(calls);
        Assert.StartsWith("issue create --title A daily release job was cancelled or timed out --label bug --label release-cancelled --label urgent ", create, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_and_cancelled_test_jobs_of_one_run_are_reported_apart()
    {
        if (Run(Jobs(windows: "cancelled", ubuntu: "failure", release: "skipped")) is not { } calls) return;

        Assert.Equal(2, calls.Count);
        Assert.Contains("--label tests-red", calls[0], StringComparison.Ordinal);
        Assert.DoesNotContain("windows", calls[0], StringComparison.Ordinal);
        Assert.Contains("- test (windows-latest): cancelled", calls[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "ahead", "o/r")] // no pull request references the issue
    [InlineData("2026-01-02T00:00:00Z", "diverged", "o/r")] // merged, and the tested commit does not hold it yet
    [InlineData("2026-01-02T00:00:00Z", "behind", "o/r")]
    [InlineData("2025-12-31T00:00:00Z", "ahead", "o/r")] // merged before the issue was opened
    [InlineData("2026-01-02T00:00:00Z", "ahead", "someone/fork")]
    public void A_red_run_comments_while_the_fix_is_still_in_work(string? mergedAt, string compare, string repository)
    {
        var open = new JsonObject { ["tests-red"] = new JsonArray(7) };

        if (Run(Jobs(ubuntu: "failure", release: "skipped"), open, mergedAt, compare, repository) is not { } calls) return;

        Assert.Equal(2, calls.Count);
        Assert.Equal("issue edit 7 --add-label bug --add-label urgent", calls[0]);
        Assert.StartsWith("issue comment 7 ", calls[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ahead")]
    [InlineData("identical")]
    public void A_red_run_after_the_fix_was_merged_replaces_the_issue(string compare)
    {
        var open = new JsonObject { ["tests-red"] = new JsonArray(7) };

        if (Run(Jobs(ubuntu: "failure", release: "skipped"), open, "2026-01-02T00:00:00Z", compare) is not { } calls) return;

        Assert.Equal(2, calls.Count);
        Assert.StartsWith("issue create --title Nightly tests are red on main ", calls[0], StringComparison.Ordinal);
        Assert.Contains("Replaces #7: #12 was merged", calls[0], StringComparison.Ordinal);
        Assert.StartsWith("issue close 7 --reason not planned --comment Replaced by #99", calls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_green_run_that_published_closes_every_open_issue()
    {
        if (Run(Jobs(), AllOpen(), publish: "true") is not { } calls) return;

        Assert.Equal(["issue close 7", "issue close 8", "issue close 9"], calls.Select(c => c[..13]));
        Assert.All(calls, c => Assert.Contains("--reason completed", c, StringComparison.Ordinal));
    }

    [Fact]
    public void Nothing_new_to_publish_opens_nothing_and_leaves_the_failed_publish_open()
    {
        if (Run(Jobs(), publish: "false") is not { } quiet) return;
        Assert.Empty(quiet);

        var calls = Run(Jobs(), AllOpen(), publish: "false")!;

        Assert.Equal(["issue close 7", "issue close 8"], calls.Select(c => c[..13]));
    }

    [Fact]
    public void A_tag_run_that_published_closes_only_the_failed_publish()
    {
        if (Run(Jobs(), AllOpen(), publish: "true", gitRef: "refs/tags/v1.2.0") is not { } calls) return;

        Assert.StartsWith("issue close 9 ", Assert.Single(calls), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failure", "skipped")]
    [InlineData("success", "success")]
    public void A_run_of_another_branch_touches_no_issue(string ubuntu, string release)
    {
        if (Run(Jobs(ubuntu: ubuntu, release: release), AllOpen(), publish: "true", gitRef: "refs/heads/topic") is not { } calls) return;

        Assert.Empty(calls);
    }

    [Fact]
    public void A_macos_job_that_lost_its_runner_is_reported_as_stopped_and_not_as_red_tests()
    {
        var jobs = Jobs(macos: "failure", release: "skipped");
        Machine(jobs[2]!, runner: 7, test: null);

        if (Run(jobs) is not { } calls) return;

        var create = Assert.Single(calls);
        Assert.StartsWith("issue create --title A daily release job was cancelled or timed out --label bug --label release-cancelled ", create, StringComparison.Ordinal);
        Assert.Contains("- test (macos-latest): failure, the runner was lost before the tests finished", create, StringComparison.Ordinal);
        Assert.Contains("Pack, push and release without macOS", create, StringComparison.Ordinal);
        Assert.DoesNotContain("tests-red", create, StringComparison.Ordinal);
    }

    [Fact]
    public void A_job_with_a_failed_test_step_is_reported_as_red_tests()
    {
        var jobs = Jobs(macos: "failure", release: "skipped");
        Machine(jobs[2]!, runner: 7, test: "failure");

        if (Run(jobs) is not { } calls) return;

        Assert.StartsWith("issue create --title Nightly tests are red on main ", Assert.Single(calls), StringComparison.Ordinal);
    }

    [Fact]
    public void A_job_that_never_got_a_runner_is_named_so()
    {
        var jobs = Jobs(macos: "cancelled", release: "skipped");
        jobs[2]!["runner_id"] = 0;
        jobs[2]!["steps"] = new JsonArray();

        if (Run(jobs) is not { } calls) return;

        // A queued job that a person cancelled has the same shape, so the words claim neither.
        Assert.Contains("- test (macos-latest): cancelled before it ran on a runner", Assert.Single(calls), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("workflow_dispatch", "1")]
    [InlineData("schedule", "2")]
    public void A_run_that_cannot_publish_without_macos_does_not_say_it_may(string trigger, string attempt)
    {
        var jobs = Jobs(macos: "failure", release: "skipped");
        Machine(jobs[2]!, runner: 7, test: null);

        if (Run(jobs, trigger: trigger, attempt: attempt) is not { } calls) return;

        var create = Assert.Single(calls);
        Assert.Contains("Nothing was published.", create, StringComparison.Ordinal);
        Assert.DoesNotContain("without macOS", create, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1", "", "0", true)]
    [InlineData("2", "github-actions[bot]", "1", true)]
    [InlineData("3", "github-actions[bot],github-actions[bot]", "2", false)]
    [InlineData("2", "a-person", "0", true)] // a rerun by hand is no automatic restart
    [InlineData("2", "", "unknown", true)] // the count cannot be read: the issue is written all the same
    public void The_stopped_issue_names_how_many_restarts_were_tried(string attempt, string actors, string tried, bool mayFollow)
    {
        var jobs = Jobs(macos: "failure", release: "skipped");
        Machine(jobs[2]!, runner: 7, test: null);
        var byAttempt = new JsonObject();
        foreach (var (actor, i) in actors.Split(',', StringSplitOptions.RemoveEmptyEntries).Select((a, i) => (a, i)))
        {
            byAttempt[$"{i + 2}"] = actor;
        }

        if (Run(jobs, attempt: attempt, actors: byAttempt) is not { } calls) return;

        var create = Assert.Single(calls);
        Assert.Contains($"Automatic restarts of the macOS job tried in this run: {tried} (at most 2).", create, StringComparison.Ordinal);
        Assert.Equal(mayFollow, create.Contains("may start it again", StringComparison.Ordinal));
    }

    [Fact]
    public void A_cancelled_job_that_is_not_a_missing_macos_machine_announces_no_restart()
    {
        if (Run(Jobs(windows: "cancelled", release: "skipped")) is not { } calls) return;

        Assert.DoesNotContain("may start it again", Assert.Single(calls), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failure", "skipped")] // red tests on another system
    [InlineData("success", "failure")] // a failed publish
    public void No_restart_is_announced_when_a_test_or_a_publish_failed(string windows, string release)
    {
        var jobs = Jobs(windows: windows, macos: "failure", release: release);
        Machine(jobs[2]!, runner: 7, test: null);

        if (Run(jobs) is not { } calls) return;

        Assert.Contains(calls, c => c.Contains("--label release-cancelled", StringComparison.Ordinal));
        Assert.All(calls, c => Assert.DoesNotContain("may start it again", c, StringComparison.Ordinal));
    }

    [Fact]
    public void A_restart_that_released_closes_the_stopped_issue()
    {
        var open = new JsonObject { ["release-cancelled"] = new JsonArray(8) };

        if (Run(Jobs(), open, publish: "true", attempt: "2") is not { } calls) return;

        Assert.StartsWith("issue close 8 --reason completed", Assert.Single(calls), StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static void Machine(JsonNode job, int runner, string? test)
    {
        job["runner_id"] = runner;
        job["steps"] = new JsonArray(
            new JsonObject { ["name"] = "Build", ["conclusion"] = "success" },
            new JsonObject { ["name"] = "Test", ["conclusion"] = test });
    }

    private static JsonObject AllOpen() => new()
    {
        ["tests-red"] = new JsonArray(7),
        ["release-cancelled"] = new JsonArray(8),
        ["publish-failed"] = new JsonArray(9),
    };

    private static JsonArray Jobs(string windows = "success", string ubuntu = "success", string macos = "success", string release = "success")
    {
        static JsonObject Job(string name, string conclusion) => new() { ["name"] = name, ["conclusion"] = conclusion };
        var publish = Job(Publish, release);
        publish["steps"] = new JsonArray(new JsonObject { ["name"] = "Push to NuGet.org", ["conclusion"] = release });
        return new JsonArray(Job("test (windows-latest)", windows), Job("test (ubuntu-latest)", ubuntu), Job("test (macos-latest)", macos), publish);
    }

    /// <summary>The writes the script made through `gh`, each with its body; null when Node is not installed.</summary>
    private List<string>? Run(JsonArray jobs, JsonObject? open = null, string? mergedAt = null, string compare = "ahead",
        string repository = "o/r", string publish = "", string gitRef = "refs/heads/main", string trigger = "schedule",
        string attempt = "1", JsonObject? actors = null)
    {
        var pulls = new JsonArray();
        if (mergedAt is not null)
        {
            pulls.Add(new JsonObject
            {
                ["source"] = new JsonObject
                {
                    ["number"] = 12,
                    ["mergedAt"] = mergedAt,
                    ["mergeCommit"] = new JsonObject { ["oid"] = "fix" },
                    ["repository"] = new JsonObject { ["nameWithOwner"] = repository },
                },
            });
        }

        var scenario = new JsonObject
        {
            ["jobs"] = jobs,
            ["actors"] = actors ?? [],
            ["open"] = open ?? [],
            ["issue"] = new JsonObject { ["createdAt"] = "2026-01-01T00:00:00Z", ["timelineItems"] = new JsonObject { ["nodes"] = pulls } },
            ["compare"] = new JsonObject { ["fix"] = compare },
        };
        var fake = Path.Combine(_folder, "gh.js");
        var calls = Path.Combine(_folder, "calls.jsonl");
        File.WriteAllText(fake, FakeGh);
        File.WriteAllText(Path.Combine(_folder, "scenario.json"), scenario.ToJsonString());
        File.Delete(calls);

        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(Script());
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["REPORT_GH"] = fake,
            ["SCENARIO"] = Path.Combine(_folder, "scenario.json"),
            ["CALLS"] = calls,
            ["RESULTS_DIR"] = Path.Combine(_folder, "results"),
            ["GH_REPO"] = "o/r",
            ["RUN_ID"] = "1",
            ["RUN_URL"] = "https://github.com/o/r/actions/runs/1",
            ["GITHUB_SHA"] = "tested",
            ["GITHUB_REF"] = gitRef,
            ["PUBLISH"] = publish,
            ["GITHUB_EVENT_NAME"] = trigger,
            ["GITHUB_RUN_ATTEMPT"] = attempt,
        })
        {
            info.Environment[name] = value;
        }

        System.Diagnostics.Process? started;
        try
        {
            started = System.Diagnostics.Process.Start(info);
        }
        catch (Win32Exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            return null;
        }

        using var process = started ?? throw new InvalidOperationException("node did not start");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output + error.Result);
        return File.Exists(calls) ? [.. File.ReadAllLines(calls).Select(line => JsonSerializer.Deserialize<string>(line)!)] : [];
    }

    private static string Script()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var script = Path.Combine(dir.FullName, ".github", "ci", "report-release.js");
            if (File.Exists(script))
            {
                return script;
            }
        }

        throw new FileNotFoundException("report-release.js was not found above the test folder.");
    }
}
