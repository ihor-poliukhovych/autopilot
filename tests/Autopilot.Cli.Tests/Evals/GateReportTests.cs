using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests.Evals;

public sealed class GateReportTests
{
    private static readonly Evidence Evidence = new(
        "001",
        new TriageResult(TriageLabel.AgentReady, "Clear.", ["returns 404"], RiskLevel.Low),
        new SelfReview("Return NotFound.", ["BooksTests.Missing"], []),
        new ReviewResult(ReviewVerdict.Approve, []));

    private static GateInput Input() => new(
        [
            new FileChange("src/Books.cs", FileChangeKind.Modified, 5, 2),
            new FileChange("tests/BooksTests.cs", FileChangeKind.Added, 20, 0),
            new FileChange("docs/logo.png", FileChangeKind.Added, 0, 0, Binary: true),
            new FileChange("src/New.cs", FileChangeKind.Renamed, 1, 1, OldPath: "src/Old.cs"),
        ],
        new TestFacts(true, true, 12, 13, 1, "log", TestCountsKnown: true),
        Evidence);

    [Fact]
    public void Report_holds_the_facts_not_just_the_outcome()
    {
        var decision = new GateDecision(GateOutcome.Rejected, [new GateFinding("scope.binary", "Binary files changed.", HighRisk: true)]);

        var report = GateReport.Create(Input(), decision, new AutopilotConfig());
        using var json = JsonDocument.Parse(report.ToJson());
        var root = json.RootElement;

        Assert.Equal("rejected", root.GetProperty("outcome").GetString());
        Assert.True(root.GetProperty("highRisk").GetBoolean());
        Assert.Equal("scope.binary", root.GetProperty("findings")[0].GetProperty("ruleId").GetString());
        Assert.Equal(4, root.GetProperty("filesChanged").GetInt32());
        Assert.Equal(9, root.GetProperty("sourceLinesChanged").GetInt32());
        Assert.Equal(20, root.GetProperty("testLinesChanged").GetInt32());
        Assert.True(root.GetProperty("buildSucceeded").GetBoolean());
        Assert.True(root.GetProperty("testsSucceeded").GetBoolean());
        Assert.Equal(12, root.GetProperty("testCountBefore").GetInt32());
        Assert.Equal(13, root.GetProperty("testCountAfter").GetInt32());
        Assert.Equal(1, root.GetProperty("skipsAdded").GetInt32());
        Assert.True(root.GetProperty("testCountsKnown").GetBoolean());

        var files = root.GetProperty("files");
        Assert.Equal("tests/BooksTests.cs", files[1].GetProperty("path").GetString());
        Assert.Equal("added", files[1].GetProperty("kind").GetString());
        Assert.True(files[1].GetProperty("test").GetBoolean());
        Assert.Equal(20, files[1].GetProperty("added").GetInt32());
        Assert.True(files[2].GetProperty("binary").GetBoolean());
        Assert.Equal("src/Old.cs", files[3].GetProperty("oldPath").GetString());

        var evidence = root.GetProperty("evidence");
        Assert.Equal("agent-ready", evidence.GetProperty("triage").GetString());
        Assert.True(evidence.GetProperty("selfReviewPresent").GetBoolean());
        Assert.Equal("approve", evidence.GetProperty("reviewVerdict").GetString());
        Assert.Equal(20, evidence.GetProperty("testLinesAdded").GetInt32());

        var table = report.FactsTable();
        Assert.Contains("| Files changed | 4 (1 binary) |", table);
        Assert.Contains("| Test count (base -> branch) | 12 -> 13 |", table);
        Assert.Contains("| Tests newly skipped | 1 |", table);
        Assert.Contains("| Tests added | unknown |", table);
        Assert.Contains("| Tests removed | unknown |", table);
        Assert.Contains("| Flaky tests (passed when run again alone) | none |", table);
        Assert.Equal(0, root.GetProperty("flakyTests").GetArrayLength());
        Assert.Contains("| `src/Old.cs -> src/New.cs` | renamed | 1 | 1 |", table);
        Assert.Contains("| `docs/logo.png` | added | binary | binary |", table);
    }

    [Fact]
    public void Report_shows_the_approval_tier_as_advice_and_the_outcome_does_not_depend_on_it()
    {
        var plain = new AutopilotConfig();
        var strict = new AutopilotConfig
        {
            Approval = new ApprovalConfig { Tiers = [new ApprovalTierRule { Name = "everything", Paths = ["**"], RequiredPeople = 9 }] },
        };

        var decisionPlain = MergeGate.Evaluate(Input(), plain);
        var decisionStrict = MergeGate.Evaluate(Input(), strict);
        var report = GateReport.Create(Input(), decisionPlain, plain);
        var strictReport = GateReport.Create(Input(), decisionStrict, strict);

        Assert.Equal(decisionPlain.Outcome, decisionStrict.Outcome);
        Assert.Equal(decisionPlain.Findings.Select(f => f.RuleId), decisionStrict.Findings.Select(f => f.RuleId));
        Assert.Equal(report.Outcome, strictReport.Outcome);
        Assert.Contains("| Approval tier (advice only) | code: 1 person needed.", report.FactsTable());
        Assert.Contains("everything: 9 people needed.", strictReport.FactsTable());
        using var json = JsonDocument.Parse(report.ToJson());
        Assert.Equal("code", json.RootElement.GetProperty("approval").GetProperty("tier").GetString());
    }

    [Fact]
    public async Task Flaky_tests_reach_the_facts_table_gate_json_warning_and_pull_request_and_the_gate_still_passes()
    {
        var input = Input() with
        {
            Tests = new TestFacts(true, true, 12, 13, 1, "log", TestCountsKnown: true) { FlakyTests = ["A.One", "B.Two"] },
        };
        var config = new AutopilotConfig();
        var decision = MergeGate.Evaluate(input, config);
        var plain = MergeGate.Evaluate(Input() with { Tests = new TestFacts(true, true, 12, 13, 1, "log", TestCountsKnown: true) }, config);

        Assert.Equal(plain.Outcome, decision.Outcome);
        var warning = Assert.Single(decision.Warnings, w => w.RuleId == MergeGate.FlakyRule);
        Assert.Contains("flaky", warning.Message);
        Assert.Contains("A.One, B.Two", warning.Message);
        Assert.DoesNotContain(plain.Warnings, w => w.RuleId == MergeGate.FlakyRule);

        var report = GateReport.Create(input, decision, config);
        Assert.Contains("| Flaky tests (passed when run again alone) | 2: `A.One`, `B.Two` |", report.FactsTable());
        using var json = JsonDocument.Parse(report.ToJson());
        Assert.Equal(new[] { "A.One", "B.Two" }, json.RootElement.GetProperty("flakyTests").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Contains(json.RootElement.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("ruleId").GetString() == MergeGate.FlakyRule);

        using var temp = new TempFolder();
        var result = await new LocalPublisher(temp.Path).PublishAsync(
            new PublishRequest(new WorkItem("001", "Fix 404", "body", []), "autopilot/001", "diff", decision, Evidence, report), CancellationToken.None);
        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("Warning [tests.flaky] flaky:", pr);
        Assert.Contains("A.One, B.Two", pr);
    }

    [Fact]
    public void Added_and_removed_tests_are_counted_listed_and_cut_after_twenty()
    {
        var added = Enumerable.Range(1, 23).Select(i => $"A.New{i:D2}").ToList();
        var input = Input() with
        {
            Tests = new TestFacts(true, true, 12, 13, 1, "log") { AddedTests = added, RemovedTests = ["B.Old", "B.With|Pipe"] },
        };

        var report = GateReport.Create(input, new GateDecision(GateOutcome.Passed, []), new AutopilotConfig());
        var table = report.FactsTable();

        Assert.Contains("| Tests added | 23: `A.New01`, ", table);
        Assert.Contains("`A.New20` (3 more not shown) |", table);
        Assert.DoesNotContain("A.New21", table);
        Assert.Contains("| Tests removed | 2: `B.Old`, `B.With\\|Pipe` |", table);
        using var json = JsonDocument.Parse(report.ToJson());
        Assert.Equal(23, json.RootElement.GetProperty("addedTests").GetArrayLength());

        var none = input with { Tests = input.Tests with { AddedTests = [], RemovedTests = [] } };
        var empty = GateReport.Create(none, new GateDecision(GateOutcome.Passed, []), new AutopilotConfig()).FactsTable();
        Assert.Contains("| Tests added | 0 |", empty);
        Assert.Contains("| Tests removed | 0 |", empty);
    }

    [Fact]
    public void Unknown_test_counts_are_said_plainly()
    {
        var input = Input() with { Tests = new TestFacts(true, false, 0, 0, 0, "log", TestCountsKnown: false) };

        var table = GateReport.Create(input, new GateDecision(GateOutcome.Rejected, []), new AutopilotConfig()).FactsTable();

        Assert.Contains("| Test count (base -> branch) | test count unknown (could not be counted) |", table);
        Assert.Contains("| Tests on a clean checkout | failed |", table);
    }

    [Fact]
    public void Warnings_reach_gate_json_and_the_facts_table()
    {
        var input = Input() with { Tests = new TestFacts(true, true, 0, 0, 0, "log", TestCountsKnown: false) };
        var decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [new GateFinding("tests.count", "test count unknown")] };

        var report = GateReport.Create(input, decision, new AutopilotConfig());
        using var json = JsonDocument.Parse(report.ToJson());

        Assert.Equal("tests.count", json.RootElement.GetProperty("warnings")[0].GetProperty("ruleId").GetString());
        Assert.Contains("test count unknown", report.FactsTable());
    }

    [Fact]
    public void New_tests_on_base_are_listed_with_their_labels_and_left_out_when_empty()
    {
        var decision = new GateDecision(GateOutcome.Passed, []);
        var withResults = Input() with
        {
            Tests = new TestFacts(true, true, 12, 13, 1, "log", TestCountsKnown: true)
            {
                NewTestsOnBase =
                [
                    new BaseTestResult("FixTests", "tests/FixTests.cs", BaseTestOutcome.FailsOnBase),
                    new BaseTestResult("NoopTests", "tests/NoopTests.cs", BaseTestOutcome.PassesOnBase),
                    new BaseTestResult("BrokenTests", "tests/BrokenTests.cs", BaseTestOutcome.DoesNotBuildOnBase),
                ],
            },
        };

        var report = GateReport.Create(withResults, decision, new AutopilotConfig());
        var table = report.FactsTable();
        using var json = JsonDocument.Parse(report.ToJson());

        Assert.Contains("| `FixTests` | `tests/FixTests.cs` | fails on base (proves the fix) |", table);
        Assert.Contains("| `NoopTests` | `tests/NoopTests.cs` | passes on base (proves nothing) |", table);
        Assert.Contains("| `BrokenTests` | `tests/BrokenTests.cs` | does not build on base |", table);
        Assert.Equal(3, json.RootElement.GetProperty("newTestsOnBase").GetArrayLength());

        foreach (var none in new IReadOnlyList<BaseTestResult>?[] { null, [] })
        {
            var input = Input() with { Tests = new TestFacts(true, true, 12, 13, 1, "log", TestCountsKnown: true) { NewTestsOnBase = none } };
            var empty = GateReport.Create(input, decision, new AutopilotConfig());
            using var emptyJson = JsonDocument.Parse(empty.ToJson());

            Assert.DoesNotContain("New tests on the base commit", empty.FactsTable());
            Assert.False(emptyJson.RootElement.TryGetProperty("newTestsOnBase", out _));
        }
    }

    [Fact]
    public async Task Cli_prints_gate_warnings_for_a_passed_item()
    {
        var decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [new GateFinding("tests.count", "test count unknown")] };
        var writer = new StringWriter();

        await Autopilot.Cli.Commands.PipelineCommands.PrintImplementAsync(
            writer, new Autopilot.Core.Pipeline.ImplementResult("001", Autopilot.Core.Pipeline.ImplementOutcome.Published, "ok", Decision: decision));

        Assert.Contains("warning [tests.count] test count unknown", writer.ToString());
    }

    [Fact]
    public async Task Publisher_writes_the_facts_to_gate_json_and_PULL_REQUEST_md()
    {
        using var temp = new TempFolder();
        var decision = new GateDecision(GateOutcome.Passed, []);
        var report = GateReport.Create(Input(), decision, new AutopilotConfig());

        var result = await new LocalPublisher(temp.Path).PublishAsync(
            new PublishRequest(new WorkItem("001", "Fix 404", "body", []), "autopilot/001", "diff", decision, Evidence, report), CancellationToken.None);

        using var gate = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Location, "gate.json")));
        Assert.Equal("passed", gate.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(13, gate.RootElement.GetProperty("testCountAfter").GetInt32());
        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("## Gate facts", pr);
        Assert.Contains("| Lines changed outside tests | 9 |\n| Size class | XS |".Replace("\n", Environment.NewLine), pr);
        Assert.Equal("XS", gate.RootElement.GetProperty("sizeClass").GetString());
    }

    [Theory]
    [InlineData(0, "XS")]
    [InlineData(10, "XS")]
    [InlineData(11, "S")]
    [InlineData(50, "S")]
    [InlineData(51, "M")]
    [InlineData(200, "M")]
    [InlineData(201, "L")]
    [InlineData(500, "L")]
    [InlineData(501, "XL")]
    public void Size_class_boundaries(int lines, string expected)
    {
        Assert.Equal(expected, GateReport.SizeClass(lines));
    }

    [Fact]
    public void Facts_table_has_the_size_class_row_right_after_lines_outside_tests()
    {
        var report = GateReport.Create(Input(), new GateDecision(GateOutcome.Passed, []), new AutopilotConfig());
        var lines = report.FactsTable().Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        var at = lines.IndexOf("| Lines changed outside tests | 9 |");
        Assert.True(at >= 0);
        Assert.Equal("| Size class | XS |", lines[at + 1]);
        Assert.Equal(GateReport.SizeClass(report.SourceLinesChanged), report.SizeClassName);
    }

    [Fact]
    public async Task Rejection_writes_gate_json_with_facts_and_a_table_in_REJECTED_md()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = EvalTestProject.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = EvalTestProject.ScriptedRunner(),
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new EvalTestProject.PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Rejected, [new GateFinding("scope.files", "Too many files.")]),
        });

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        var folder = ProjectPaths.RunFolder(repo.Root, "001");
        using var gate = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "gate.json")));
        Assert.Equal("rejected", gate.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, gate.RootElement.GetProperty("filesChanged").GetInt32());
        Assert.Equal(4, gate.RootElement.GetProperty("testCountBefore").GetInt32());
        var rejected = File.ReadAllText(Path.Combine(folder, "REJECTED.md"));
        Assert.Contains("## Gate facts", rejected);
        Assert.Contains("| `tests/CalcTests.cs` | added, test | 1 | 0 |", rejected);
        Assert.Contains("| Size class | XS |", rejected);
    }
}
