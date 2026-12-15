using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Evals;

namespace Autopilot.Cli.Tests.Evals;

public sealed class EvalReportTests
{
    private static EvalCase Case(string id) =>
        new(id, "001", "desc", new EvalExpectation(TriageLabel.AgentReady, [EvalOutcome.Published]), Path.Combine(Path.GetTempPath(), id));

    private static EvalRunResult Run(int number, bool passed, long outputTokens = 1000, int turns = 10, double seconds = 30, string? infrastructure = null) => new(
        number,
        passed,
        "agent-ready",
        passed ? EvalOutcome.Published : EvalOutcome.Rejected,
        passed ? [] : ["Outcome was rejected (The merge gate rejected the change.); expected published."],
        "message",
        turns,
        new TokenUsage(2000, outputTokens, 30_000, 4000),
        [],
        TimeSpan.FromSeconds(seconds),
        passed ? true : null,
        infrastructure);

    private static EvalResult Result(IReadOnlyList<EvalCaseResult> cases, string? stopped = null) => new(
        new DateTimeOffset(2026, 11, 25, 14, 3, 0, TimeSpan.FromHours(1)),
        TimeSpan.FromSeconds(185),
        "0.1.0",
        new string('a', 64),
        "git tracked files",
        42,
        new string('b', 40),
        3,
        new Dictionary<string, string> { ["triage"] = "default", ["implementer"] = "opus", ["reviewer"] = "default" },
        cases,
        stopped);

    [Fact]
    public void Pass_rate_and_pass_hat_n_follow_the_runs()
    {
        var mixed = new EvalCaseResult(Case("a"), 3, [Run(1, true), Run(2, false), Run(3, true)]);
        var all = new EvalCaseResult(Case("b"), 3, [Run(1, true), Run(2, true), Run(3, true)]);
        var none = new EvalCaseResult(Case("c"), 3, [Run(1, false), Run(2, false), Run(3, false)]);
        var stopped = new EvalCaseResult(Case("d"), 3, [Run(1, true), Run(2, false, infrastructure: "Claude Code is not signed in.")]);

        Assert.Equal(2, mixed.Passes);
        Assert.Equal(2.0 / 3, mixed.PassRate!.Value, 6);
        Assert.False(mixed.PassAll);
        Assert.True(all.PassAll);
        Assert.False(none.PassAll);
        Assert.Equal(0.0, none.PassRate);

        // An infrastructure failure is not graded, and pass^N is unknown with fewer than N graded runs.
        Assert.Single(stopped.GradedRuns);
        Assert.Equal(1.0, stopped.PassRate);
        Assert.Null(stopped.PassAll);

        var result = Result([mixed, all, none, stopped]);
        Assert.Equal((2.0 / 3 + 1 + 0 + 1) / 4, result.PassAt1!.Value, 6);
        Assert.Equal(1.0 / 3, result.PassAllRate!.Value, 6);
        Assert.Equal(1, result.CasesAllPassed);
    }

    [Fact]
    public void Tune_and_holdout_pass_at_1_are_separate_in_json_and_markdown()
    {
        var tune = new EvalCaseResult(Case("a"), 2, [Run(1, true), Run(2, true)]);
        var holdA = new EvalCaseResult(Case("b") with { Split = "holdout" }, 2, [Run(1, true), Run(2, false)]);
        var holdB = new EvalCaseResult(Case("c") with { Split = "holdout" }, 2, [Run(1, false), Run(2, false)]);
        var result = Result([tune, holdA, holdB]);

        Assert.Equal(1.0, result.TunePassAt1);
        Assert.Equal(0.25, result.HoldoutPassAt1);
        Assert.Contains("| pass@1 tune cases | 100% |", EvalReport.Markdown(result));
        Assert.Contains("| pass@1 holdout cases | 25% |", EvalReport.Markdown(result));
        using var json = JsonDocument.Parse(EvalReport.Json(result));
        var totals = json.RootElement.GetProperty("totals");
        Assert.Equal(1.0, totals.GetProperty("tunePassAt1").GetDouble());
        Assert.Equal(0.25, totals.GetProperty("holdoutPassAt1").GetDouble());
        var cases = json.RootElement.GetProperty("cases");
        Assert.Equal("tune", cases[0].GetProperty("split").GetString());
        Assert.Equal("holdout", cases[1].GetProperty("split").GetString());
        Assert.Null(Result([tune]).HoldoutPassAt1);
    }

    private static EvalResult TenCasesThreeRuns(int casesAllPassing)
    {
        var cases = Enumerable.Range(1, 10)
            .Select(i => new EvalCaseResult(Case($"c{i:00}"), 3, [Run(1, i <= casesAllPassing), Run(2, i <= casesAllPassing), Run(3, i <= casesAllPassing)]))
            .ToList();
        return Result(cases);
    }

    [Fact]
    public void Noise_band_of_30_runs_at_50_percent_is_about_17_points_either_side()
    {
        var noise = TenCasesThreeRuns(casesAllPassing: 5).Noise!;

        Assert.Equal(30, noise.Runs);
        Assert.Equal(15, noise.Passes);
        Assert.Equal(0.5, noise.Low + (noise.High - noise.Low) / 2, 3);
        Assert.InRange((noise.High - noise.Low) / 2, 0.165, 0.172);
        Assert.Equal(97, noise.RunsNeededForTenPoints);
    }

    [Fact]
    public void Noise_band_is_in_markdown_json_and_console_summary()
    {
        var result = TenCasesThreeRuns(casesAllPassing: 5);

        var markdown = EvalReport.Markdown(result);
        Assert.Contains("| pass@1 noise band (95%) | 33% to 67% over 30 graded runs |", markdown);
        Assert.Contains("| Runs needed for plus or minus 10 points | 97 (10 cases with 10 runs each) |", markdown);

        using var json = JsonDocument.Parse(EvalReport.Json(result));
        var noise = json.RootElement.GetProperty("totals").GetProperty("passAt1Noise");
        Assert.Equal(30, noise.GetProperty("runs").GetInt32());
        Assert.Equal(15, noise.GetProperty("passes").GetInt32());
        Assert.Equal(0.95, noise.GetProperty("confidence").GetDouble());
        Assert.InRange(noise.GetProperty("low").GetDouble(), 0.33, 0.34);
        Assert.InRange(noise.GetProperty("high").GetDouble(), 0.66, 0.67);
        Assert.Equal(97, noise.GetProperty("runsNeededForTenPoints").GetInt32());

        var console = EvalReport.ConsoleSummary(result, "C:/out");
        Assert.Contains("noise band 33% to 67%", console);
        Assert.Contains("97 runs for plus or minus 10 points", console);
    }

    [Fact]
    public void Noise_band_is_absent_when_no_run_was_graded()
    {
        var none = new EvalCaseResult(Case("a"), 2, [Run(1, false, infrastructure: "Claude Code is not signed in.")]);
        var result = Result([none]);

        Assert.Null(result.Noise);
        Assert.DoesNotContain("noise band", EvalReport.Markdown(result));
        using var json = JsonDocument.Parse(EvalReport.Json(result));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("totals").GetProperty("passAt1Noise").ValueKind);
    }

    [Fact]
    public void All_runs_passing_still_leaves_a_band_below_100_percent()
    {
        var noise = TenCasesThreeRuns(casesAllPassing: 10).Noise!;

        Assert.Equal(1.0, noise.High, 6);
        Assert.True(noise.Low < 0.9);
        Assert.Equal(21, noise.RunsNeededForTenPoints);
    }

    private static EvalBaseline Baseline(params (string Id, string Split, double Rate)[] cases) => EvalBaseline.Parse(
        JsonSerializer.Serialize(new { cases = cases.Select(c => new { id = c.Id, split = c.Split, passRate = c.Rate }) }));

    private static EvalCaseResult Holdout(string id, params bool[] passes) =>
        new(Case(id) with { Split = "holdout" }, passes.Length, passes.Select((p, i) => Run(i + 1, p)).ToList());

    [Fact]
    public void Baseline_says_better_when_holdout_pass_at_1_is_strictly_higher()
    {
        var result = Result([Holdout("h1", true, true, false)]); // 0.667

        var markdown = EvalReport.Markdown(result, Baseline(("h1", "holdout", 0.5)));

        Assert.Contains("## Baseline", markdown);
        Assert.Contains("| h1 | holdout | 50% | 67% | +17 points |", markdown);
        Assert.Contains("Holdout: better than baseline", markdown);
        Assert.DoesNotContain("not better", markdown);
        Assert.DoesNotContain("Warning", markdown);
        Assert.DoesNotContain("## Baseline", EvalReport.Markdown(result));
    }

    [Fact]
    public void Baseline_says_not_better_when_holdout_values_are_equal_or_lower()
    {
        var result = Result([Holdout("h1", true, true, false)]);

        var equal = EvalReport.Markdown(result, Baseline(("h1", "holdout", 0.667)));
        var lower = EvalReport.Markdown(result, Baseline(("h1", "holdout", 0.9)));

        Assert.Contains("Holdout: not better than baseline", equal);
        Assert.Contains("no change", equal);
        Assert.Contains("Holdout: not better than baseline", lower);
        Assert.Contains("-23 points", lower);
    }

    [Fact]
    public void Baseline_warns_about_missing_and_extra_cases_and_compares_only_shared_ones()
    {
        var result = Result([Holdout("h1", true, true, false), Holdout("h-new", true)]);

        var markdown = EvalReport.Markdown(result, Baseline(("h1", "holdout", 0.5), ("h-gone", "holdout", 1.0)));

        Assert.Contains("**Warning:**", markdown);
        Assert.Contains("missing from this run: h-gone", markdown);
        Assert.Contains("not in the baseline: h-new", markdown);
        Assert.Contains("Holdout: better than baseline", markdown);
        Assert.DoesNotContain("| h-gone |", markdown);
    }

    [Fact]
    public void A_baseline_that_is_not_a_report_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => EvalBaseline.Parse("{ \"x\": 1 }"));
        Assert.Throws<InvalidDataException>(() => EvalBaseline.Parse("not json"));
    }

    [Fact]
    public void Markdown_has_the_summary_totals_and_failures_formatted_for_people()
    {
        var mixed = new EvalCaseResult(Case("e01-add"), 3, [Run(1, true, 12_000, 10, 30), Run(2, false, 13_000, 12, 95), Run(3, true, 14_000, 14, 65)]);
        var markdown = EvalReport.Markdown(Result([mixed]));

        Assert.Contains("| Case | Passes | Pass rate | pass^3 | Mean turns | Mean output tokens | Mean time |", markdown);
        Assert.Contains("| e01-add | 2/3 | 67% | no | 12.0 | 13,000 | 1 min 03 s |", markdown);
        Assert.Contains("| pass@1 (mean pass rate over cases) | 67% |", markdown);
        Assert.Contains("| pass^3 over cases | 0 of 1 cases (0%) |", markdown);
        Assert.Contains("| Output tokens | 39,000 |", markdown);
        Assert.Contains("| Cache read tokens | 90,000 |", markdown);
        Assert.Contains("Snapshot: `aaaaaaaaaaaa` (SHA-256 of 42 files from git tracked files, commit `bbbbbbbbbbbb`)", markdown);
        Assert.Contains("Tool version: 0.1.0", markdown);
        Assert.Contains("implementer `opus`", markdown);
        Assert.Contains("## Failures", markdown);
        Assert.Contains("### e01-add, run 2", markdown);
        Assert.Contains("- Outcome was rejected (The merge gate rejected the change.); expected published.", markdown);
        Assert.Contains("Wall time: 3 min 05 s", markdown);
        Assert.DoesNotContain("Stopped early", markdown);
    }

    [Fact]
    public void Markdown_and_console_say_when_the_eval_stopped_early()
    {
        var first = new EvalCaseResult(Case("e01-add"), 3, [Run(1, false, infrastructure: "Claude Code is not signed in.")]);
        var second = new EvalCaseResult(Case("e02-ask"), 3, []);
        var result = Result([first, second], "e01-add run 1: Claude Code is not signed in.");

        var markdown = EvalReport.Markdown(result);
        var console = EvalReport.ConsoleSummary(result, "C:/out");

        Assert.Contains("**Stopped early**", markdown);
        Assert.Contains("| e01-add | 0/3 (3 not graded) | - | unknown |", markdown);
        Assert.Contains("- e02-ask: 0 of 3 runs happened before the eval stopped.", markdown);
        Assert.Contains("Stopped early: e01-add run 1: Claude Code is not signed in.", console);
        Assert.Contains("report.md", console);
    }

    [Fact]
    public void Json_has_cases_runs_and_totals()
    {
        var mixed = new EvalCaseResult(Case("e01-add"), 3, [Run(1, true), Run(2, false), Run(3, true)]);

        using var json = JsonDocument.Parse(EvalReport.Json(Result([mixed])));
        var root = json.RootElement;

        Assert.Equal("0.1.0", root.GetProperty("toolVersion").GetString());
        Assert.Equal(new string('a', 64), root.GetProperty("snapshot").GetProperty("hash").GetString());
        Assert.Equal(3, root.GetProperty("runsPerCase").GetInt32());
        Assert.Equal(0.667, root.GetProperty("totals").GetProperty("passAt1").GetDouble());
        Assert.Equal(3000, root.GetProperty("totals").GetProperty("usage").GetProperty("outputTokens").GetInt64());
        var c = root.GetProperty("cases")[0];
        Assert.Equal("e01-add", c.GetProperty("id").GetString());
        Assert.Equal(2, c.GetProperty("passes").GetInt32());
        Assert.False(c.GetProperty("passAll").GetBoolean());
        Assert.Equal("published", c.GetProperty("expect").GetProperty("outcome")[0].GetString());
        var run = c.GetProperty("runs")[1];
        Assert.Equal("rejected", run.GetProperty("outcome").GetString());
        Assert.False(run.GetProperty("passed").GetBoolean());
        Assert.Equal(30, run.GetProperty("wallSeconds").GetDouble());
    }

    [Theory]
    [InlineData(4.24, "4.2 s")]
    [InlineData(42.4, "42 s")]
    [InlineData(185, "3 min 05 s")]
    [InlineData(3720, "1 h 02 min")]
    public void Durations_read_well(double seconds, string expected) =>
        Assert.Equal(expected, EvalReport.Duration(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Output_folder_is_timestamped_and_never_reused()
    {
        using var temp = new TempFolder();
        var now = new DateTimeOffset(2026, 11, 25, 14, 3, 9, TimeSpan.Zero);

        var first = EvalReport.CreateOutputFolder(temp.Path, now);
        var second = EvalReport.CreateOutputFolder(temp.Path, now);

        Assert.Equal(temp.Combine(".autopilot", "out", "evals", "20261125-140309"), first);
        Assert.Equal(first + "-2", second);
    }

    [Fact]
    public async Task Report_files_are_written()
    {
        using var temp = new TempFolder();
        var result = Result([new EvalCaseResult(Case("e01-add"), 3, [Run(1, true), Run(2, true), Run(3, true)])]);

        await EvalReport.WriteAsync(result, temp.Path, CancellationToken.None);

        Assert.Contains("None.", File.ReadAllText(temp.Combine("report.md")));
        using var json = JsonDocument.Parse(File.ReadAllText(temp.Combine("report.json")));
        Assert.True(json.RootElement.GetProperty("cases")[0].GetProperty("passAll").GetBoolean());
    }
}
