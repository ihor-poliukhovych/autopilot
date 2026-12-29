using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Autopilot.Core.Tests.Docs;

/// <summary>
/// ADR 0294: the script that decides whether a run may release without macOS (.github/ci/macos-gate.js), run in Node
/// with a fake `gh`. The job shapes and annotation texts are those GitHub gave on 2026-12-27 and 2026-12-28. When Node is
/// not installed each test returns without asserting; in CI it fails.
/// </summary>
[Trait("Category", "Convention")]
public sealed class ReleaseMacOsGateTests : IDisposable
{
    private const string FakeGh = """
        const fs = require("fs");
        const url = process.argv[3];
        const s = JSON.parse(fs.readFileSync(process.env.SCENARIO, "utf8"));
        const answer = (value) => { if (value === undefined) process.exit(1); process.stdout.write(JSON.stringify(value)); };
        let m;
        if ((m = /\/actions\/runs\/(\d+)\/jobs/.exec(url))) answer({ total_count: s.jobs[m[1]].length, jobs: s.jobs[m[1]] });
        else if (url.includes("/actions/workflows/release.yml/runs")) {
          const query = new URL(url, "http://x/").searchParams;
          const listed = s.runs.filter((r) => !query.get("branch") || r.head_branch === query.get("branch"));
          answer({ workflow_runs: listed.slice(0, Number(query.get("per_page") || 30)) });
        }
        else if ((m = /\/actions\/runs\/(\d+)$/.exec(url))) answer(s.runs.find((r) => String(r.id) === m[1]));
        else if ((m = /\/check-runs\/(\d+)\/annotations/.exec(url))) answer(s.annotations[m[1]]);
        else process.exit(1);
        """;

    private const string NoRunner = "The job was not acquired by Runner of type hosted even after multiple attempts";
    private const string Lost = "The hosted runner lost communication with the server. Anything in your workflow that terminates the runner process can cause this error.";
    private const string Capacity = "Due to capacity constraints, jobs targeting macOS arm64 runners may experience longer queue times.";

    private readonly string _folder = Directory.CreateTempSubdirectory("release-gate-").FullName;
    private readonly JsonArray _runs = [];
    private readonly JsonObject _jobs = [];
    private readonly JsonObject _annotations = [];
    private int _nextJob = 1000;

    /// <summary>Every history starts with a run that passed on macOS: without one nothing is released.</summary>
    public ReleaseMacOsGateTests() => AddRun(900, "2026-01-01", Mac.Green, "workflow_dispatch");

    private enum Mac { Green, NoMachine, Lost, RedTests, CancelledByAPerson, TimedOut, FailedStepThenLost, FailedForAnotherReason }

    [Theory]
    [InlineData(nameof(Mac.NoMachine), nameof(Mac.NoMachine))]
    [InlineData(nameof(Mac.Lost), nameof(Mac.NoMachine))]
    [InlineData(nameof(Mac.NoMachine), nameof(Mac.Lost))]
    public void Two_scheduled_days_without_a_macos_machine_allow_the_release(string yesterday, string today)
    {
        AddRun(1, "2026-03-01", Parse(yesterday));
        AddRun(2, "2026-03-02", Parse(today));

        Assert.NotEqual(false, Allowed(2));
    }

    [Theory]
    [InlineData(nameof(Mac.RedTests))]
    [InlineData(nameof(Mac.CancelledByAPerson))]
    [InlineData(nameof(Mac.TimedOut))]
    [InlineData(nameof(Mac.FailedStepThenLost))]
    [InlineData(nameof(Mac.FailedForAnotherReason))]
    [InlineData(nameof(Mac.Green))]
    public void Anything_else_than_a_missing_or_lost_machine_today_releases_nothing(string today)
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Parse(today));

        Assert.NotEqual(true, Allowed(2));
    }

    [Theory]
    [InlineData(nameof(Mac.RedTests))]
    [InlineData(nameof(Mac.CancelledByAPerson))]
    [InlineData(nameof(Mac.TimedOut))]
    [InlineData(nameof(Mac.Green))]
    public void The_day_before_must_also_have_had_no_machine(string yesterday)
    {
        AddRun(1, "2026-03-01", Parse(yesterday));
        AddRun(2, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(2));
    }

    [Fact]
    public void One_day_is_not_enough_and_neither_is_a_day_with_a_gap()
    {
        AddRun(2, "2026-03-03", Mac.NoMachine);
        Assert.NotEqual(true, Allowed(2));

        AddRun(1, "2026-03-01", Mac.NoMachine);
        Assert.NotEqual(true, Allowed(2));
    }

    [Fact]
    public void A_manual_run_is_no_second_day_and_releases_nothing_itself()
    {
        AddRun(1, "2026-03-01", Mac.NoMachine, "workflow_dispatch");
        AddRun(2, "2026-03-02", Mac.NoMachine);
        Assert.NotEqual(true, Allowed(2));

        AddRun(3, "2026-03-03", Mac.NoMachine, "workflow_dispatch");
        Assert.NotEqual(true, Allowed(3));
    }

    [Fact]
    public void A_rerun_is_no_second_day()
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        _jobs["1"]!.AsArray().Add(Job("test (macos-latest)", Mac.NoMachine, attempt: 2));
        _runs[^1]!["run_attempt"] = 2;
        _runs[^1]!["run_started_at"] = "2026-03-02T18:00:00Z";

        Assert.NotEqual(true, Allowed(1));
    }

    [Theory]
    [InlineData(nameof(Mac.NoMachine), true)]
    [InlineData(nameof(Mac.Green), false)]
    [InlineData(nameof(Mac.RedTests), false)]
    public void A_day_with_restarts_counts_only_when_every_attempt_had_no_machine(string restarted, bool allowed)
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        _jobs["1"]!.AsArray().Add(Job("test (macos-latest)", Parse(restarted), attempt: 2));
        _jobs["1"]!.AsArray().Add(Job("test (macos-latest)", Mac.NoMachine, attempt: 3));
        _runs[^1]!["run_attempt"] = 3;
        AddRun(2, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(!allowed, Allowed(2));
    }

    [Fact]
    public void A_rerun_of_an_older_scheduled_run_releases_nothing_without_macos()
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);
        AddRun(3, "2026-03-03", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Red_macos_tests_in_an_earlier_attempt_of_either_day_release_nothing(int run)
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);
        _jobs[$"{run}"]!.AsArray().Add(Job("test (macos-latest)", Mac.RedTests, attempt: 0));

        Assert.NotEqual(true, Allowed(2));
    }

    [Theory]
    [InlineData(nameof(Mac.RedTests), false)]
    [InlineData(nameof(Mac.TimedOut), false)]
    [InlineData(nameof(Mac.Green), true)]
    public void The_last_macos_result_on_main_must_not_be_red(string last, bool allowed)
    {
        AddRun(1, "2026-02-27", Parse(last), "workflow_dispatch");
        AddRun(2, "2026-02-28", Mac.CancelledByAPerson);
        AddRun(3, "2026-03-01", Mac.NoMachine);
        AddRun(4, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(!allowed, Allowed(4));
    }

    [Theory]
    [InlineData("test (windows-latest)")]
    [InlineData("test (ubuntu-latest)")]
    public void Windows_and_ubuntu_are_always_required(string system)
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);
        var job = _jobs["2"]!.AsArray().Single(j => (string?)j!["name"] == system)!;
        job["conclusion"] = "cancelled";

        Assert.NotEqual(true, Allowed(2));
    }

    [Theory]
    [InlineData(null)] // the annotations cannot be read
    [InlineData("")] // no failure annotation
    [InlineData("The runner has received a shutdown signal.")]
    public void A_job_github_does_not_explain_as_a_machine_problem_releases_nothing(string? message)
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);
        var id = $"{(int)_jobs["2"]!.AsArray().Single(j => (string?)j!["name"] == "test (macos-latest)")!["id"]!}";
        if (message is null) _annotations.Remove(id);
        else _annotations[id] = message.Length == 0 ? new JsonArray() : Annotations(message);

        Assert.NotEqual(true, Allowed(2));
    }

    [Fact]
    public void Without_a_macos_pass_in_the_history_nothing_is_released()
    {
        _runs.Clear();
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(2));
    }

    [Fact]
    public void Red_macos_tests_do_not_drop_out_of_sight_behind_newer_runs()
    {
        AddRun(1, "2026-02-01", Mac.RedTests);
        for (var i = 0; i < 101; i++) AddRun(100 + i, "2026-02-02", Mac.CancelledByAPerson, "workflow_dispatch");
        AddRun(2, "2026-03-01", Mac.NoMachine);
        AddRun(3, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(3));
    }

    [Theory]
    [InlineData("push")]
    [InlineData("workflow_dispatch")]
    public void Red_macos_tests_of_a_version_tag_run_release_nothing(string trigger)
    {
        AddRun(1, "2026-02-28", Mac.RedTests, trigger, branch: "v1.2.0");
        AddRun(2, "2026-03-01", Mac.NoMachine);
        AddRun(3, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(3));
    }

    [Theory]
    [InlineData("v1.2.0", "o/r")] // the tag may sit on an older commit of main
    [InlineData("topic", "o/r")]
    [InlineData("v2-rewrite", "o/r")]
    [InlineData("main", "someone/fork")]
    public void A_pass_outside_main_hides_no_red_macos_tests(string branch, string repository)
    {
        AddRun(1, "2026-02-27", Mac.RedTests);
        AddRun(2, "2026-02-28", Mac.Green, "workflow_dispatch", branch, repository);
        AddRun(3, "2026-03-01", Mac.NoMachine);
        AddRun(4, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(4));
    }

    [Theory]
    [InlineData("topic", "o/r")]
    [InlineData("v2-rewrite", "o/r")]
    [InlineData("main", "someone/fork")]
    public void Red_tests_and_scheduled_runs_of_other_branches_and_forks_change_nothing(string branch, string repository)
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-01", Mac.RedTests, "schedule", branch, repository);
        AddRun(3, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(false, Allowed(3));
    }

    [Fact]
    public void A_manual_run_still_going_with_a_failed_macos_test_step_releases_nothing()
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);
        AddRun(3, "2026-03-02", Mac.RedTests, "workflow_dispatch");
        var job = _jobs["3"]!.AsArray().Single(j => (string?)j!["name"] == "test (macos-latest)")!;
        job["status"] = "in_progress";
        job["conclusion"] = null;
        _runs[^1]!["status"] = "in_progress";
        _runs[^1]!["created_at"] = "2026-03-02T12:00:00Z";

        Assert.NotEqual(true, Allowed(2));
    }

    [Fact]
    public void Another_branch_releases_nothing()
    {
        AddRun(1, "2026-03-01", Mac.NoMachine);
        AddRun(2, "2026-03-02", Mac.NoMachine);

        Assert.NotEqual(true, Allowed(2, "refs/heads/topic"));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static Mac Parse(string value) => Enum.Parse<Mac>(value);

    private void AddRun(int id, string day, Mac mac, string trigger = "schedule", string branch = "main", string repository = "o/r")
    {
        _runs.Add(new JsonObject
        {
            ["id"] = id,
            ["event"] = trigger,
            ["status"] = "completed",
            ["head_branch"] = branch,
            ["head_repository"] = new JsonObject { ["full_name"] = repository },
            ["run_attempt"] = 1,
            ["created_at"] = $"{day}T09:00:00Z",
        });
        _jobs[$"{id}"] = new JsonArray(Job("test (windows-latest)", Mac.Green), Job("test (ubuntu-latest)", Mac.Green), Job("test (macos-latest)", mac));
    }

    private JsonObject Job(string name, Mac result, int attempt = 1)
    {
        static JsonObject Step(string step, string? conclusion) => new() { ["name"] = step, ["conclusion"] = conclusion };
        var id = _nextJob++;
        var (conclusion, runner, test, message) = result switch
        {
            Mac.Green => ("success", 7, "success", null),
            Mac.NoMachine => ("cancelled", 0, null, NoRunner),
            Mac.Lost => ("failure", 7, "", Lost),
            Mac.RedTests => ("failure", 7, "failure", "Process completed with exit code 1."),
            Mac.CancelledByAPerson => ("cancelled", 0, null, "The run was canceled by @someone."),
            Mac.TimedOut => ("cancelled", 7, "cancelled", "The job has exceeded the maximum execution time of 1h15m0s"),
            Mac.FailedStepThenLost => ("failure", 7, "failure", Lost),
            _ => ("failure", 7, "", "Process completed with exit code 1."),
        };
        var steps = new JsonArray();
        if (test is not null) steps.Add(Step("Test", test.Length == 0 ? null : test));
        _annotations[$"{id}"] = message is null ? new JsonArray() : Annotations(message);
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["conclusion"] = conclusion,
            ["run_attempt"] = attempt,
            ["runner_id"] = runner,
            ["steps"] = steps,
        };
    }

    private static JsonArray Annotations(string failure) => new(
        new JsonObject { ["annotation_level"] = "failure", ["message"] = failure },
        new JsonObject { ["annotation_level"] = "notice", ["message"] = Capacity });

    /// <summary>What the script wrote for the job's `allowed` output; null when Node is not installed.</summary>
    private bool? Allowed(int run, string gitRef = "refs/heads/main")
    {
        var scenario = new JsonObject { ["runs"] = NewestFirst(), ["jobs"] = _jobs.DeepClone(), ["annotations"] = _annotations.DeepClone() };
        var fake = Path.Combine(_folder, "gh.js");
        var output = Path.Combine(_folder, "output.txt");
        File.WriteAllText(fake, FakeGh);
        File.WriteAllText(Path.Combine(_folder, "scenario.json"), scenario.ToJsonString());
        File.Delete(output);

        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(Path.Combine(RepositoryRoot(), ".github", "ci", "macos-gate.js"));
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["REPORT_GH"] = fake,
            ["SCENARIO"] = Path.Combine(_folder, "scenario.json"),
            ["GITHUB_OUTPUT"] = output,
            ["GH_REPO"] = "o/r",
            ["RUN_ID"] = $"{run}",
            ["GITHUB_REF"] = gitRef,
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
        var log = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, log + error.Result);
        var written = File.ReadAllText(output).Trim();
        Assert.Contains(written, new[] { "allowed=true", "allowed=false" });
        return written == "allowed=true";
    }

    private JsonArray NewestFirst() =>
        [.. _runs.OrderByDescending(r => (string?)r!["created_at"], StringComparer.Ordinal).Select(r => r!.DeepClone())];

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
