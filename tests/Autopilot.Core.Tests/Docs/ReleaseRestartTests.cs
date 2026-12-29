using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Autopilot.Core.Tests.Docs;

/// <summary>
/// ADR 0318: the script that decides whether the macOS job of a release run is started again
/// (.github/ci/restart-macos.js), run in Node with a fake `gh` that records every call that writes. When Node is not
/// installed each test returns without asserting; in CI it fails.
/// </summary>
[Trait("Category", "Convention")]
public sealed class ReleaseRestartTests : IDisposable
{
    private const string FakeGh = """
        const fs = require("fs");
        const args = process.argv.slice(2);
        const s = JSON.parse(fs.readFileSync(process.env.SCENARIO, "utf8"));
        const answer = (value) => { if (value === undefined) process.exit(1); process.stdout.write(JSON.stringify(value)); };
        if (args[0] !== "api" || args.length !== 2) {
          fs.appendFileSync(process.env.CALLS, args.join(" ") + "\n");
          process.exit(s.rerunFails ? 1 : 0);
        }
        let m;
        if (args[1].includes("/jobs?filter=all")) answer(s.jobs && { total_count: s.noTotal ? undefined : s.total ?? s.jobs.length, jobs: s.jobs });
        else if (args[1].includes("/actions/workflows/release.yml/runs?event=schedule&branch=main&")) answer({ workflow_runs: [{ id: s.newest }] });
        else if (/\/actions\/runs\/1$/.test(args[1])) answer(s.run);
        else if ((m = /\/check-runs\/(\d+)\/annotations/.exec(args[1]))) answer(s.annotations[m[1]]);
        else process.exit(1);
        """;

    private const string NoRunner = "The job was not acquired by Runner of type hosted even after multiple attempts";
    private const string Lost = "The hosted runner lost communication with the server. Anything in your workflow that terminates the runner process can cause this error.";
    private const string Mac = "test (macos-latest)";
    private const string Publish = "Pack, push and release";
    private const string PublishWithoutMac = "Pack, push and release without macOS";

    private readonly string _folder = Directory.CreateTempSubdirectory("release-restart-").FullName;
    private readonly JsonObject _annotations = [];
    private readonly JsonObject _run = new()
    {
        ["id"] = 1,
        ["path"] = ".github/workflows/release.yml",
        ["event"] = "schedule",
        ["status"] = "completed",
        ["conclusion"] = "failure",
        ["head_branch"] = "main",
        ["head_repository"] = new JsonObject { ["full_name"] = "o/r" },
        ["run_attempt"] = 1,
        ["created_at"] = Ago(TimeSpan.FromHours(1)),
    };
    private readonly JsonArray _jobs = [];
    private int _nextJob = 1000;
    private long _newest = 1;
    private int? _total;
    private bool _noTotal;
    private bool _rerunFails;

    public ReleaseRestartTests() => Attempt(1);

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void A_missing_or_lost_machine_starts_the_macos_job_again(int attempt, bool lost)
    {
        if (attempt == 2) Attempt(2);
        var mac = Job(Mac, attempt);
        if (lost) LoseRunner(mac, attempt);

        if (Restarted(attempt) is not { } calls) return;

        Assert.Equal([$"api --method POST repos/o/r/actions/jobs/{(int)mac["id"]!}/rerun"], calls);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void The_limit_is_two_restarts(int attempt)
    {
        for (var i = 2; i <= attempt; i++) Attempt(i);

        Assert.Empty(Restarted(attempt) ?? []);
    }

    [Theory]
    [InlineData("event", "push")]
    [InlineData("event", "workflow_dispatch")]
    [InlineData("event", "pull_request")]
    [InlineData("head_branch", "v1.2.0")]
    [InlineData("head_branch", "topic")]
    [InlineData("path", ".github/workflows/build.yml")]
    [InlineData("status", "in_progress")]
    [InlineData("conclusion", "cancelled")] // a person cancelled the run
    [InlineData("conclusion", "success")]
    [InlineData("conclusion", null)]
    public void Only_a_failed_scheduled_release_run_of_main_is_restarted(string field, string? value)
    {
        _run[field] = value;

        Assert.Empty(Restarted() ?? []);
    }

    [Fact]
    public void A_run_of_a_fork_is_not_restarted()
    {
        _run["head_repository"]!["full_name"] = "someone/fork";

        Assert.Empty(Restarted() ?? []);
    }

    [Theory]
    [InlineData("test (windows-latest)", "failure")] // red tests or a failed build
    [InlineData("test (ubuntu-latest)", "failure")]
    [InlineData("test (windows-latest)", "cancelled")]
    [InlineData(Publish, "failure")]
    [InlineData(Publish, "success")]
    [InlineData(PublishWithoutMac, "success")]
    [InlineData(PublishWithoutMac, "failure")]
    [InlineData(PublishWithoutMac, null)]
    public void Nothing_is_restarted_after_red_tests_or_a_publish(string name, string? conclusion)
    {
        Job(name, 1)["conclusion"] = conclusion;

        Assert.Empty(Restarted() ?? []);
    }

    [Fact]
    public void Red_tests_of_an_earlier_attempt_stay_in_the_way()
    {
        Attempt(2);
        Job("test (windows-latest)", 1)["conclusion"] = "failure";

        Assert.Empty(Restarted(2) ?? []);
    }

    [Fact]
    public void Red_macos_tests_of_an_earlier_attempt_stay_in_the_way()
    {
        Attempt(2);
        var first = Job(Mac, 1);
        first["conclusion"] = "failure";
        first["runner_id"] = 7;
        first["steps"] = new JsonArray(new JsonObject { ["name"] = "Test", ["conclusion"] = "failure" });
        _annotations[$"{(int)first["id"]!}"] = Annotations("Process completed with exit code 1.");

        Assert.Empty(Restarted(2) ?? []);
    }

    /// <summary>A person ran it again after the event: the run is in another attempt than the one that started this.</summary>
    [Fact]
    public void A_run_in_another_attempt_by_now_is_not_restarted()
    {
        Attempt(2);

        Assert.Empty(Restarted(attempt: 1) ?? []);
    }

    [Theory]
    [InlineData(Publish)]
    [InlineData(PublishWithoutMac)]
    public void A_job_list_without_a_publish_job_restarts_nothing(string name)
    {
        _jobs.Remove(Job(name, 1));

        Assert.Empty(Restarted() ?? []);
    }

    [Theory]
    [InlineData("failure", 7, "failure", Lost)] // a failed test or build step
    [InlineData("failure", 7, "", "Process completed with exit code 1.")]
    [InlineData("cancelled", 0, null, "The run was canceled by @someone.")]
    [InlineData("cancelled", 7, "cancelled", "The job has exceeded the maximum execution time of 1h15m0s")]
    [InlineData("timed_out", 7, "", Lost)]
    [InlineData("success", 7, "success", null)]
    [InlineData("cancelled", 0, null, "")] // no failure annotation
    [InlineData("cancelled", 0, null, null)] // the annotations cannot be read
    public void A_macos_job_that_ended_for_anything_but_the_machine_is_not_restarted(string conclusion, int runner, string? test, string? message)
    {
        var mac = Job(Mac, 1);
        mac["conclusion"] = conclusion;
        mac["runner_id"] = runner;
        mac["steps"] = test is null ? new JsonArray() : new JsonArray(new JsonObject { ["name"] = "Test", ["conclusion"] = test.Length == 0 ? null : test });
        var id = $"{(int)mac["id"]!}";
        if (message is null) _annotations.Remove(id);
        else _annotations[id] = message.Length == 0 ? new JsonArray() : Annotations(message);

        Assert.Empty(Restarted() ?? []);
    }

    [Fact]
    public void A_run_older_than_the_wait_is_not_restarted()
    {
        _run["created_at"] = Ago(TimeSpan.FromHours(7));

        Assert.Empty(Restarted() ?? []);
    }

    [Theory]
    [InlineData("newer run")]
    [InlineData("no job count")]
    [InlineData("no jobs answer")]
    [InlineData("more than one page")]
    [InlineData("no macos job")]
    [InlineData("no windows job")]
    [InlineData("no creation time")]
    public void A_state_that_cannot_be_read_clearly_restarts_nothing(string state)
    {
        switch (state)
        {
            case "newer run": _newest = 2; break;
            case "no job count": _noTotal = true; break;
            case "more than one page": _total = 200; break;
            case "no macos job": _jobs.Remove(Job(Mac, 1)); break;
            case "no windows job": _jobs.Remove(Job("test (windows-latest)", 1)); break;
            case "no creation time": _run.Remove("created_at"); break;
        }

        Assert.Empty(Restarted(noJobs: state == "no jobs answer") ?? []);
    }

    [Fact]
    public void A_restart_call_that_fails_ends_the_job_red()
    {
        _rerunFails = true;

        if (Restarted(expectedExit: 1) is not { } calls) return;

        Assert.Single(calls); // tried once, never again
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Ago(TimeSpan age) => (DateTime.UtcNow - age).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>One attempt of a run: Windows and Ubuntu green, macOS without a machine, the release skipped.</summary>
    private void Attempt(int attempt)
    {
        _run["run_attempt"] = attempt;
        Add("test (windows-latest)", "success", attempt);
        Add("test (ubuntu-latest)", "success", attempt);
        var mac = Add(Mac, "cancelled", attempt);
        mac["runner_id"] = 0;
        mac["steps"] = new JsonArray();
        _annotations[$"{(int)mac["id"]!}"] = Annotations(NoRunner);
        Add(Publish, "skipped", attempt);
        Add(PublishWithoutMac, "skipped", attempt);
    }

    private JsonObject Add(string name, string conclusion, int attempt)
    {
        var job = new JsonObject
        {
            ["id"] = _nextJob++,
            ["name"] = name,
            ["conclusion"] = conclusion,
            ["run_attempt"] = attempt,
            ["runner_id"] = 7,
            ["steps"] = new JsonArray(),
        };
        _jobs.Add(job);
        return job;
    }

    private JsonObject Job(string name, int attempt) =>
        _jobs.Single(j => (string?)j!["name"] == name && (int)j["run_attempt"]! == attempt)!.AsObject();

    private void LoseRunner(JsonObject job, int attempt)
    {
        job["conclusion"] = "failure";
        job["runner_id"] = 7;
        job["steps"] = new JsonArray(new JsonObject { ["name"] = "Test", ["conclusion"] = null });
        _annotations[$"{(int)Job(Mac, attempt)["id"]!}"] = Annotations(Lost);
    }

    private static JsonArray Annotations(string failure) => new(
        new JsonObject { ["annotation_level"] = "failure", ["message"] = failure },
        new JsonObject { ["annotation_level"] = "notice", ["message"] = "Due to capacity constraints, jobs may queue." });

    /// <summary>The writes the script made through `gh`; null when Node is not installed.</summary>
    private List<string>? Restarted(int attempt = 1, bool noJobs = false, int expectedExit = 0)
    {
        var scenario = new JsonObject
        {
            ["run"] = _run.DeepClone(),
            ["jobs"] = noJobs ? null : _jobs.DeepClone(),
            ["total"] = _total,
            ["noTotal"] = _noTotal,
            ["annotations"] = _annotations.DeepClone(),
            ["newest"] = _newest,
            ["rerunFails"] = _rerunFails,
        };
        var fake = Path.Combine(_folder, "gh.js");
        var calls = Path.Combine(_folder, "calls.txt");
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
            ["GH_REPO"] = "o/r",
            ["DEFAULT_BRANCH"] = "main",
            ["RUN_ID"] = "1",
            ["RUN_ATTEMPT"] = attempt.ToString(CultureInfo.InvariantCulture),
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
        Assert.True(process.ExitCode == expectedExit, output + error.Result);
        return File.Exists(calls) ? [.. File.ReadAllLines(calls)] : [];
    }

    private static string Script()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var script = Path.Combine(dir.FullName, ".github", "ci", "restart-macos.js");
            if (File.Exists(script))
            {
                return script;
            }
        }

        throw new FileNotFoundException("restart-macos.js was not found above the test folder.");
    }
}
