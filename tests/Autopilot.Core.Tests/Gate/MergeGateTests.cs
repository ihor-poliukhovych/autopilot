using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

public class MergeGateTests
{
    private static readonly AutopilotConfig Config = new();

    private static FileChange Source(string path = "src/App/Service.cs", int added = 10, int removed = 2) =>
        new(path, FileChangeKind.Modified, added, removed);

    private static FileChange Test(string path = "tests/App.Tests/ServiceTests.cs", int added = 20, int removed = 0) =>
        new(path, FileChangeKind.Modified, added, removed);

    // The test class of the change fails on the base, as a test of a change should (evidence.test-change).
    private static TestFacts GoodTests() => new(true, true, 10, 11, 0, "ok")
    {
        NewTestsOnBase = [new BaseTestResult("ServiceTests", "tests/App.Tests/ServiceTests.cs", BaseTestOutcome.FailsOnBase)],
    };

    private static Evidence GoodEvidence() => new(
        "42",
        new TriageResult(TriageLabel.AgentReady, "clear", ["works"], RiskLevel.Low),
        new SelfReview("did it", ["ServiceTests.Works"], []),
        new ReviewResult(ReviewVerdict.Approve, []));

    private static GateInput Clean(
        IReadOnlyList<FileChange>? changes = null,
        TestFacts? tests = null,
        Evidence? evidence = null) =>
        new(changes ?? [Source(), Test()], tests ?? GoodTests(), evidence ?? GoodEvidence());

    private static GateDecision Run(GateInput input, AutopilotConfig? config = null) =>
        MergeGate.Evaluate(input, config ?? Config);

    private static IReadOnlyList<string> Rules(GateDecision decision) =>
        decision.Findings.Select(f => f.RuleId).ToList();

    private static GateFinding Single(GateDecision decision, string ruleId)
    {
        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        return Assert.Single(decision.Findings, f => f.RuleId == ruleId);
    }

    [Fact]
    public void Clean_change_passes()
    {
        var decision = Run(Clean());

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Empty(decision.Findings);
        Assert.False(decision.HighRisk);
    }

    [Fact]
    public void Failed_regenerate_command_is_a_finding_that_names_it()
    {
        var failed = GoodEvidence() with
        {
            RegenerateFailures = ["The command \"gen docs\" that regenerates generated files failed (exit code 1)."],
        };

        var finding = Single(Run(Clean(evidence: failed)), "generated.regenerate");

        Assert.Contains("\"gen docs\"", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Protected_paths_cover_autopilot_folder()
    {
        Assert.Contains(".autopilot/**", MergeGate.ProtectedPaths);
        Assert.Contains(".mcp.json", MergeGate.ProtectedPaths);
    }

    // ---------- scope.files ----------

    [Fact]
    public void Too_many_files_is_rejected()
    {
        var changes = Enumerable.Range(1, 7).Select(i => Source($"src/F{i}.cs", 1, 0)).Append(Test()).ToList();

        var finding = Single(Run(Clean(changes)), "scope.files");
        Assert.Contains("7", finding.Message);
        Assert.Contains("6", finding.Message);
    }

    [Fact]
    public void Files_at_the_limit_pass()
    {
        var changes = Enumerable.Range(1, 6).Select(i => Source($"src/F{i}.cs", 1, 0)).Append(Test()).ToList();

        Assert.DoesNotContain("scope.files", Rules(Run(Clean(changes))));
    }

    [Fact]
    public void Test_files_do_not_count_toward_the_file_limit()
    {
        var changes = Enumerable.Range(1, 6).Select(i => Source($"src/F{i}.cs", 1, 0))
            .Concat(Enumerable.Range(1, 20).Select(i => Test($"tests/App.Tests/F{i}Tests.cs", 50, 0))).ToList();

        Assert.Equal(GateOutcome.Passed, Run(Clean(changes)).Outcome);
    }

    // ---------- scope.source-lines (test lines have no limit) ----------

    [Fact]
    public void Too_many_source_lines_is_rejected()
    {
        var finding = Single(Run(Clean([Source(added: 100, removed: 51), Test()])), "scope.source-lines");
        Assert.Contains("151", finding.Message);
        Assert.Contains("150", finding.Message);
    }

    [Fact]
    public void Source_lines_at_the_limit_pass_and_test_lines_do_not_count()
    {
        var decision = Run(Clean([Source(added: 100, removed: 50), Test(added: 290)]));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void Any_number_of_test_lines_passes()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean([Source(), Test(added: 4000, removed: 1500)])).Outcome);
    }

    [Fact]
    public void Test_paths_from_config_decide_what_a_test_is()
    {
        var config = Config with { Gate = Config.Gate with { TestPaths = ["specs/**"], MaxSourceLinesChanged = 5 } };
        var changes = new[] { Source(added: 1, removed: 0), new FileChange("tests/X.cs", FileChangeKind.Modified, 50, 0) };

        var decision = MergeGate.Evaluate(Clean(changes), config);

        Assert.Contains("scope.source-lines", Rules(decision));
        Assert.Contains("evidence.test-change", Rules(decision));
    }

    // ---------- paths.allowed ----------

    [Fact]
    public void Change_outside_writable_paths_is_rejected()
    {
        var finding = Single(Run(Clean([Source(), Test(), new("docs/notes.md", FileChangeKind.Added, 3, 0)])), "paths.allowed");
        Assert.Contains("docs/notes.md", finding.Message);
    }

    [Fact]
    public void Windows_style_paths_inside_writable_paths_pass()
    {
        var decision = Run(Clean([Source(@"src\App\Service.cs"), Test(@".\tests\App.Tests\ServiceTests.cs")]));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void Rename_from_outside_writable_paths_is_rejected()
    {
        var rename = new FileChange("src/Moved.cs", FileChangeKind.Renamed, 0, 0, OldPath: "tools/Original.cs");

        var finding = Single(Run(Clean([rename, Test()])), "paths.allowed");
        Assert.Contains("tools/Original.cs", finding.Message);
        Assert.DoesNotContain("src/Moved.cs", finding.Message);
    }

    [Fact]
    public void Rename_inside_writable_paths_passes()
    {
        var rename = new FileChange("src/Moved.cs", FileChangeKind.Renamed, 0, 0, OldPath: "src/Original.cs");

        Assert.Equal(GateOutcome.Passed, Run(Clean([rename, Test()])).Outcome);
    }

    [Fact]
    public void Deleting_a_file_outside_writable_paths_is_rejected()
    {
        var decision = Run(Clean([Source(), Test(), new("build.ps1", FileChangeKind.Deleted, 0, 10)]));

        Assert.Contains("build.ps1", Single(decision, "paths.allowed").Message);
    }

    // ---------- paths.protected ----------

    [Fact]
    public void Change_to_autopilot_folder_is_rejected_even_when_writable()
    {
        var config = Config with { WritablePaths = ["**"] };
        var change = new FileChange(".autopilot/autopilot.json", FileChangeKind.Modified, 1, 1);

        var decision = MergeGate.Evaluate(Clean([Source(), Test(), change]), config);

        Assert.Contains(".autopilot/autopilot.json", Single(decision, "paths.protected").Message);
    }

    [Fact]
    public void Rename_out_of_autopilot_folder_is_rejected()
    {
        var config = Config with { WritablePaths = ["**"] };
        var rename = new FileChange("src/rules.json", FileChangeKind.Renamed, 0, 0, OldPath: @".autopilot\autopilot.json");

        var decision = MergeGate.Evaluate(Clean([rename, Test()]), config);

        Assert.Contains("paths.protected", Rules(decision));
    }

    [Fact]
    public void Protected_check_is_case_insensitive()
    {
        var config = Config with { WritablePaths = ["**"] };
        var decision = MergeGate.Evaluate(Clean([Source(), Test(), new(".AUTOPILOT/tasks/1.md", FileChangeKind.Added, 1, 0)]), config);

        Assert.Contains("paths.protected", Rules(decision));
    }

    // ---------- paths.risk ----------

    [Fact]
    public void Risk_path_is_rejected_as_high_risk()
    {
        var decision = Run(Clean([Source("src/App/App.csproj", 1, 0), Test()]));

        var finding = Single(decision, "paths.risk");
        Assert.True(finding.HighRisk);
        Assert.True(decision.HighRisk);
        Assert.Contains("src/App/App.csproj", finding.Message);
    }

    [Fact]
    public void Risk_path_at_root_is_rejected()
    {
        var decision = Run(Clean([Source(), Test()]), Config with { WritablePaths = ["**"] });
        Assert.Equal(GateOutcome.Passed, decision.Outcome);

        var risky = Run(Clean([Source(), Test(), new("appsettings.json", FileChangeKind.Modified, 1, 1)]),
            Config with { WritablePaths = ["**"] });
        Assert.True(Single(risky, "paths.risk").HighRisk);
    }

    [Fact]
    public void Non_risk_findings_are_not_high_risk()
    {
        var decision = Run(Clean(tests: GoodTests() with { BuildSucceeded = false }));

        Assert.False(decision.HighRisk);
    }

    // ---------- paths.needs-person ----------

    private static readonly AutopilotConfig AllWritable = Config with { WritablePaths = ["**"] };

    private static GateDecision RunWith(params FileChange[] extra) =>
        Run(Clean([Source(), Test(), .. extra]), AllWritable);

    [Fact]
    public void Needs_person_list_has_the_built_in_patterns()
    {
        string[] expected =
            ["**/CLAUDE.md", "**/CLAUDE.local.md", "**/AGENTS.md", "**/.claude/**", ".github/workflows/**", "**/.gitattributes", "src/Autopilot.Core/Prompts/*.md",
             "src/Autopilot.Core/Prompts/*.schema.json", "src/Autopilot.Core/Prompts/PromptLibrary.cs",
             "src/Autopilot.Core/Policy/**", "src/Autopilot.Core/Gate/**",
             "src/Autopilot.Core/Facts/**", "src/Autopilot.Core/Paths/GlobMatcher.cs",
             "src/Autopilot.Core/Process/**", "src/Autopilot.Core/PullRequests/AutoMerge.cs",
             "src/Autopilot.Core/PullRequests/GitHubPublisher.cs", "src/Autopilot.Core/Pipeline/NeedsPersonHold.cs",
             "src/Autopilot.Core/Pool/PoolMaster*.cs", "src/Autopilot.Core/Pool/MasterAnswering.cs",
             "src/Autopilot.Core/Pool/DeferRules.cs", "src/Autopilot.ClaudeCode/**",
             "src/Autopilot.Core/Pool/PoolAutoMergeGuard.cs", "src/Autopilot.Core/Pool/PublishedMergeGate.cs",
             "src/Autopilot.Core/Pool/SecurityTask.cs", "src/Autopilot.Cli/Program.cs",
             "src/Autopilot.Cli/CliApp.cs", "src/Autopilot.Cli/Commands/HookCommand.cs"];
        Assert.Equal(expected, MergeGate.NeedsPersonPaths);
    }

    [Theory]
    [InlineData("CLAUDE.md")]
    [InlineData("AGENTS.md")]
    [InlineData(".claude/settings.json")]
    [InlineData(".claude/agents/deep/x.md")]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".gitattributes")]
    [InlineData("src/api/CLAUDE.md")]
    [InlineData("src/AGENTS.md")]
    [InlineData("CLAUDE.local.md")]
    [InlineData("apps/web/.claude/settings.json")]
    [InlineData("src/.gitattributes")]
    [InlineData("src/Autopilot.Core/Prompts/triage.schema.json")]
    [InlineData("src/Autopilot.Core/Prompts/PromptLibrary.cs")]
    [InlineData("src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs")]
    [InlineData("src/Autopilot.Core/Gate/MergeGate.cs")]
    [InlineData("src/Autopilot.Core/Facts/GateFactsCollector.cs")]
    [InlineData("src/Autopilot.Core/Paths/GlobMatcher.cs")]
    [InlineData("src/Autopilot.Core/Process/ChildEnvironment.cs")]
    [InlineData("src/Autopilot.Core/PullRequests/AutoMerge.cs")]
    [InlineData("src/Autopilot.Core/PullRequests/GitHubPublisher.cs")]
    [InlineData("src/Autopilot.Core/Pipeline/NeedsPersonHold.cs")]
    [InlineData("src/Autopilot.Core/Pool/PoolMaster.cs")]
    [InlineData("src/Autopilot.Core/Pool/PoolMasterReview.cs")]
    [InlineData("src/Autopilot.Core/Pool/MasterAnswering.cs")]
    [InlineData("src/Autopilot.Core/Pool/DeferRules.cs")]
    [InlineData("src/Autopilot.ClaudeCode/ClaudeArgumentBuilder.cs")]
    [InlineData("src/Autopilot.ClaudeCode/Hooks/AnyFile.cs")]
    [InlineData("src/Autopilot.Core/Pool/PoolAutoMergeGuard.cs")]
    [InlineData("src/Autopilot.Core/Pool/PublishedMergeGate.cs")]
    [InlineData("src/Autopilot.Core/Pool/SecurityTask.cs")]
    [InlineData("src/Autopilot.Cli/Program.cs")]
    [InlineData("src/Autopilot.Cli/CliApp.cs")]
    [InlineData("src/Autopilot.Cli/Commands/HookCommand.cs")]
    [InlineData("src/Autopilot.Core/Prompts/implementer.md")]
    [InlineData("claude.MD")]
    public void Needs_person_path_gets_a_high_risk_finding(string path)
    {
        var decision = RunWith(new FileChange(path, FileChangeKind.Modified, 1, 0));

        var finding = Single(decision, "paths.needs-person");
        Assert.True(finding.HighRisk);
        Assert.True(decision.HighRisk);
        Assert.Contains(path, finding.Message);
    }

    [Fact]
    public void Needs_person_path_with_backslashes_matches()
    {
        var decision = RunWith(new FileChange(@".github\workflows\ci.yml", FileChangeKind.Modified, 1, 0));

        Assert.Contains(".github/workflows/ci.yml", Single(decision, "paths.needs-person").Message);
    }

    [Fact]
    public void Rename_where_only_the_old_path_matches_gets_the_finding()
    {
        var rename = new FileChange("docs/Agents-old.md", FileChangeKind.Renamed, 0, 0, OldPath: "AGENTS.md");

        var finding = Single(RunWith(rename), "paths.needs-person");
        Assert.Contains("AGENTS.md", finding.Message);
        Assert.DoesNotContain("docs/Agents-old.md", finding.Message);
    }

    [Fact]
    public void The_mcp_file_of_the_repository_is_protected_when_added_changed_or_renamed_away()
    {
        foreach (var change in new[]
        {
            new FileChange(".mcp.json", FileChangeKind.Added, 1, 0),
            new FileChange(".mcp.json", FileChangeKind.Modified, 1, 1),
            new FileChange("docs/mcp.json", FileChangeKind.Renamed, 0, 0, OldPath: ".mcp.json"),
        })
        {
            Assert.Contains(RunWith(change).Findings, f => f.RuleId == "paths.protected");
        }

        Assert.DoesNotContain(RunWith(new FileChange("samples/.mcp.json", FileChangeKind.Added, 1, 0)).Findings, f => f.RuleId == "paths.protected");
    }

    [Theory]
    [InlineData("docs/CLAUDE.md.bak")]
    [InlineData("src/Other/prompts.md")]
    [InlineData("src/Autopilot.Core/Prompts/sub/x.md")]
    [InlineData("src/Autopilot.Core/Prompts/x.txt")]
    [InlineData("docs/AGENTS.md.bak")]
    [InlineData("docs/MY-AGENTS.md")]
    [InlineData("src/Autopilot.Core/Pool/PoolRunner.cs")]
    [InlineData("src/Autopilot.Core/PullRequests/PrWatcher.cs")]
    [InlineData("src/Autopilot.Core/Paths/SamePathComparer.cs")]
    [InlineData("src/Autopilot.Core/Pipeline/AutopilotPipeline.cs")]
    [InlineData("src/Autopilot.Cli/Commands/TaskCommand.cs")]
    public void Other_paths_do_not_get_the_needs_person_finding(string path)
    {
        var decision = RunWith(new FileChange(path, FileChangeKind.Modified, 1, 0));

        Assert.DoesNotContain("paths.needs-person", Rules(decision));
    }

    [Fact]
    public void Needs_person_finding_names_every_matching_file()
    {
        var decision = RunWith(
            new FileChange("CLAUDE.md", FileChangeKind.Modified, 1, 0),
            new FileChange(".gitattributes", FileChangeKind.Modified, 1, 0));

        var message = Single(decision, "paths.needs-person").Message;
        Assert.Contains("CLAUDE.md", message);
        Assert.Contains(".gitattributes", message);
    }

    // ---------- tests.* ----------

    [Fact]
    public void Failed_build_is_rejected()
    {
        Single(Run(Clean(tests: GoodTests() with { BuildSucceeded = false })), "tests.build");
    }

    [Fact]
    public void Failed_tests_are_rejected()
    {
        Single(Run(Clean(tests: GoodTests() with { TestsSucceeded = false })), "tests.pass");
    }

    [Theory]
    [InlineData("A,B", "A,B", null, "A, B")] // the same failures: only a warning
    [InlineData("A", "A,C", "C", "A")] // only the new one rejects
    [InlineData("", "A", "A", null)] // the base passes
    [InlineData(null, "A", "", null)] // base names unknown: as before
    [InlineData("A", null, "", null)] // branch names unknown
    [InlineData("A", "", "", null)] // the branch run names no failure
    public void Tests_that_fail_on_the_base_too_do_not_reject(string? before, string? after, string? rejected, string? warned)
    {
        static string[]? Split(string? names) => names?.Split(',', StringSplitOptions.RemoveEmptyEntries);

        var decision = Run(Clean(tests: GoodTests() with { TestsSucceeded = false, FailedTestsBefore = Split(before), FailedTestsAfter = Split(after) }));

        if (rejected is null)
        {
            Assert.DoesNotContain("tests.pass", Rules(decision));
        }
        else
        {
            var expected = warned is null
                ? "Tests failed on a clean checkout of the branch. See the gate log."
                : $"Tests failed on a clean checkout of the branch that do not fail on the base: {rejected}. See the gate log.";
            Assert.Equal(expected, Single(decision, "tests.pass").Message);
        }

        if (warned is null)
        {
            Assert.DoesNotContain(decision.Warnings, w => w.RuleId == "tests.base-failing");
        }
        else
        {
            Assert.EndsWith($": {warned}.", Assert.Single(decision.Warnings, w => w.RuleId == "tests.base-failing").Message, StringComparison.Ordinal);
        }

        // Base failures alone start no test fix round.
        Assert.Equal(rejected is not null, Autopilot.Core.Pipeline.GateFix.Classify(decision, null)?.TestsFailed == true);
    }

    [Fact]
    public void Dropping_test_count_is_rejected()
    {
        var finding = Single(Run(Clean(tests: GoodTests() with { TestCountBefore = 12, TestCountAfter = 11 })), "tests.count");
        Assert.Contains("12", finding.Message);
        Assert.Contains("11", finding.Message);
    }

    [Fact]
    public void Same_test_count_passes()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean(tests: GoodTests() with { TestCountBefore = 11, TestCountAfter = 11 })).Outcome);
    }

    [Fact]
    public void Added_skips_are_rejected()
    {
        Assert.Contains("2", Single(Run(Clean(tests: GoodTests() with { SkipsAdded = 2 })), "tests.skips").Message);
    }

    [Fact]
    public void Deleted_test_file_is_rejected()
    {
        var deleted = new FileChange("tests/App.Tests/OldTests.cs", FileChangeKind.Deleted, 0, 40);

        var finding = Single(Run(Clean([Source(), Test(), deleted])), "tests.deleted");
        Assert.Contains("tests/App.Tests/OldTests.cs", finding.Message);
    }

    [Fact]
    public void Deleted_source_file_is_not_a_deleted_test()
    {
        var deleted = new FileChange("src/App/Old.cs", FileChangeKind.Deleted, 0, 10);

        Assert.DoesNotContain("tests.deleted", Rules(Run(Clean([Source(), Test(), deleted]))));
    }

    [Fact]
    public void Renaming_a_test_file_out_of_test_paths_counts_as_deleted()
    {
        var rename = new FileChange("src/App/Hidden.cs", FileChangeKind.Renamed, 0, 0, OldPath: "tests/App.Tests/HiddenTests.cs");

        Assert.Contains("tests.deleted", Rules(Run(Clean([rename, Test()]))));
    }

    [Fact]
    public void Renaming_a_test_file_within_test_paths_is_fine()
    {
        var rename = new FileChange("tests/App.Tests/NewTests.cs", FileChangeKind.Renamed, 2, 0, OldPath: "tests/App.Tests/OldTests.cs");
        var pureRename = rename with { AddedLines = 0 };

        Assert.Equal(GateOutcome.Passed, Run(Clean([Source(), rename])).Outcome);

        // A rename with no added line is not a test change (evidence.test-change), but never a deletion.
        Assert.Equal(["evidence.test-change"], Rules(Run(Clean([Source(), pureRename]))));
    }

    // ---------- evidence.* ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Missing_work_item_is_rejected(string id)
    {
        Single(Run(Clean(evidence: GoodEvidence() with { WorkItemId = id })), "evidence.work-item");
    }

    [Fact]
    public void Missing_triage_is_rejected()
    {
        Single(Run(Clean(evidence: GoodEvidence() with { Triage = null })), "evidence.triage");
    }

    [Fact]
    public void Triage_needs_human_is_rejected()
    {
        var triage = new TriageResult(TriageLabel.NeedsHuman, "unclear", [], RiskLevel.Medium);

        Assert.Contains("NeedsHuman", Single(Run(Clean(evidence: GoodEvidence() with { Triage = triage })), "evidence.triage").Message);
    }

    [Fact]
    public void Missing_self_review_is_rejected()
    {
        Single(Run(Clean(evidence: GoodEvidence() with { SelfReview = null })), "evidence.self-review");
    }

    [Fact]
    public void Missing_review_is_rejected()
    {
        Single(Run(Clean(evidence: GoodEvidence() with { Review = null })), "evidence.review");
    }

    [Fact]
    public void Review_requesting_changes_is_rejected()
    {
        var review = new ReviewResult(ReviewVerdict.RequestChanges, ["bug"]);

        Single(Run(Clean(evidence: GoodEvidence() with { Review = review })), "evidence.review");
    }

    // ---------- evidence.review of a delta attempt (ADR 0056) ----------

    private static readonly ReviewResult Approve = new(ReviewVerdict.Approve, []);

    private static Evidence DeltaEvidence(IReadOnlyList<Autopilot.Core.Pipeline.ApprovedRound> earlier, bool fullReview = false, ReviewResult? now = null) =>
        GoodEvidence() with
        {
            Review = now ?? Approve,
            Delta = new Autopilot.Core.Pipeline.DeltaEvidence("abc123", "the merge conflicted", earlier, fullReview, ["src/App/Service.cs"]),
        };

    [Fact]
    public void A_delta_approval_passes_with_the_earlier_approval()
    {
        var decision = Run(Clean(evidence: DeltaEvidence([new("abc123", 1, Approve)])));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void A_delta_approval_without_an_earlier_approval_is_rejected()
    {
        Assert.Contains("no approved review", Single(Run(Clean(evidence: DeltaEvidence([]))), "evidence.review").Message, StringComparison.Ordinal);

        var asked = new Autopilot.Core.Pipeline.ApprovedRound("abc123", 1, new ReviewResult(ReviewVerdict.RequestChanges, ["bug"]));
        Assert.Contains("abc123", Single(Run(Clean(evidence: DeltaEvidence([asked]))), "evidence.review").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_delta_review_that_asks_for_changes_is_rejected_whatever_was_approved_before()
    {
        var evidence = DeltaEvidence([new("abc123", 1, Approve)], now: new ReviewResult(ReviewVerdict.RequestChanges, ["bug"]));

        Single(Run(Clean(evidence: evidence)), "evidence.review");
    }

    [Fact]
    public void A_delta_attempt_whose_reviewer_read_the_whole_change_needs_only_that_verdict()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean(evidence: DeltaEvidence([], fullReview: true))).Outcome);
    }

    [Fact]
    public void Source_change_without_test_change_is_rejected()
    {
        Single(Run(Clean([Source()])), "evidence.test-change");
    }

    private static GateInput WithBase(BaseTestOutcome outcome, Evidence? evidence = null) =>
        Clean(tests: GoodTests() with { NewTestsOnBase = [new BaseTestResult("ServiceTests", "tests/App.Tests/ServiceTests.cs", outcome)] }, evidence: evidence);

    [Fact]
    public void Test_class_that_passes_on_the_base_is_rejected_and_named()
    {
        // Also the case of a test change that only adds a comment: the class passes on the base.
        var finding = Single(Run(WithBase(BaseTestOutcome.PassesOnBase)), "evidence.test-change");

        Assert.Contains("no added or changed test fails on the base", finding.Message);
        Assert.Contains("ServiceTests", finding.Message);
    }

    [Theory]
    [InlineData(BaseTestOutcome.FailsOnBase)]
    [InlineData(BaseTestOutcome.DoesNotBuildOnBase)]
    public void Test_class_that_fails_or_does_not_build_on_the_base_satisfies_the_rule(BaseTestOutcome outcome)
    {
        Assert.Equal(GateOutcome.Passed, Run(WithBase(outcome)).Outcome);
    }

    [Fact]
    public void Without_a_base_run_the_added_line_check_stays_and_the_gate_warns()
    {
        var decision = Run(Clean(tests: GoodTests() with { NewTestsOnBase = null }));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Contains(decision.Warnings, w => w.RuleId == "evidence.test-change" && w.Message.Contains("not run on the base"));
        Single(Run(Clean([Source(), Test(added: 0, removed: 1)], GoodTests() with { NewTestsOnBase = null })), "evidence.test-change");
    }

    [Fact]
    public void A_dotnet_change_whose_test_files_declare_no_test_class_is_rejected()
    {
        // An empty list is "read, and there is no test class" (a comment in a helper, a data file); null is "not possible".
        var decision = Run(Clean(tests: GoodTests() with { NewTestsOnBase = [] }));

        var finding = Single(decision, "evidence.test-change");
        Assert.Contains("declare no test class", finding.Message);
    }

    private static GateDecision OnBase(params (string Class, BaseTestOutcome Outcome)[] results) =>
        Run(Clean(tests: GoodTests() with { NewTestsOnBase = [.. results.Select(r => new BaseTestResult(r.Class, $"tests/App.Tests/{r.Class}.cs", r.Outcome))] }));

    [Fact]
    public void A_class_that_was_left_out_does_not_turn_the_rejection_of_an_unproven_change_into_a_warning_only()
    {
        var decision = OnBase(("NoopTests", BaseTestOutcome.PassesOnBase), ("SlowTests", BaseTestOutcome.NotRunOnBase));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        var hold = Assert.Single(decision.Warnings, w => w.RuleId == MergeGate.TestsNotRunRule);
        Assert.Contains("pass there too: NoopTests.", hold.Message, StringComparison.Ordinal);
        Assert.Contains("leaves them out: SlowTests.", hold.Message, StringComparison.Ordinal);
        Assert.Same(hold, Autopilot.Core.PullRequests.AutoMergeRules.PersonHold(decision));
    }

    [Theory]
    [InlineData(BaseTestOutcome.FailsOnBase)]
    [InlineData(BaseTestOutcome.DoesNotBuildOnBase)]
    public void A_proven_change_is_not_held_for_a_class_that_was_left_out(BaseTestOutcome proof)
    {
        var decision = OnBase(("FixTests", proof), ("NoopTests", BaseTestOutcome.PassesOnBase), ("SlowTests", BaseTestOutcome.NotRunOnBase));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Null(Autopilot.Core.PullRequests.AutoMergeRules.PersonHold(decision));
        Assert.Contains("SlowTests", Assert.Single(decision.Warnings, w => w.RuleId == MergeGate.TestChangeRule).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(BaseTestOutcome.PassesOnBase)]
    [InlineData(BaseTestOutcome.NotRunOnBase)]
    [InlineData(BaseTestOutcome.EnvironmentOnBase)]
    public void A_class_that_failed_on_the_base_only_from_the_environment_holds_the_change_when_nothing_else_proves_it(BaseTestOutcome other)
    {
        // ADR 0346.
        var decision = OnBase(("SiteTests", BaseTestOutcome.EnvironmentOnBase), ("OtherTests", other));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        var hold = Autopilot.Core.PullRequests.AutoMergeRules.PersonHold(decision);
        Assert.Equal(MergeGate.TestsNotRunRule, hold?.RuleId);
        Assert.Contains("only because of the computer", hold!.Message, StringComparison.Ordinal);
        Assert.Contains("SiteTests", hold.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(BaseTestOutcome.FailsOnBase)]
    [InlineData(BaseTestOutcome.DoesNotBuildOnBase)]
    public void A_proven_change_is_not_held_for_a_class_that_failed_from_the_environment(BaseTestOutcome proof) =>
        Assert.Null(Autopilot.Core.PullRequests.AutoMergeRules.PersonHold(OnBase(("FixTests", proof), ("SiteTests", BaseTestOutcome.EnvironmentOnBase))));

    private static AutopilotConfig TestedWith(string command) => new() { Commands = new CommandsConfig { Build = "dotnet build", Test = command } };

    private static GateDecision PythonTests(string testCommand, params FileChange[] tests) =>
        Run(Clean([Source("src/tools/report.py"), .. tests], GoodTests() with { NewTestsOnBase = null }), TestedWith(testCommand));

    [Fact]
    public void Python_tests_in_a_dotnet_project_are_not_rejected_and_hold_the_change_for_a_person()
    {
        // ADR 0336: dotnet test does not run them, so nothing proved the change.
        var decision = PythonTests("dotnet test App.slnx", Test("tests/tools/test_report.py"));

        Assert.Empty(decision.Findings);
        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        var hold = Assert.Single(decision.Warnings, w => w.RuleId == MergeGate.TestsNotRunRule);
        Assert.Contains("not run, neither on the base", hold.Message, StringComparison.Ordinal);
        Assert.Contains("A person must review", hold.Message, StringComparison.Ordinal);
        Assert.Contains("tests/tools/test_report.py", hold.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(decision.Warnings, w => w.RuleId == "evidence.test-change");
    }

    [Fact]
    public void Python_tests_next_to_web_tests_hold_the_change_too()
    {
        var decision = PythonTests("dotnet test", Test("tests/tools/test_report.py"), Test("tests/web/App.test.tsx"));

        Assert.Contains(decision.Warnings, w => w.RuleId == MergeGate.TestsNotRunRule);
    }

    [Fact]
    public void Tests_the_command_can_run_and_web_tests_alone_are_not_held()
    {
        // A Python project runs its own tests; web tests alone keep the warning of ADR 0264.
        Assert.DoesNotContain(PythonTests("pytest", Test("tests/test_report.py")).Warnings, w => w.RuleId == MergeGate.TestsNotRunRule);
        var web = PythonTests("dotnet test", Test("tests/web/App.test.tsx"));
        Assert.DoesNotContain(web.Warnings, w => w.RuleId == MergeGate.TestsNotRunRule);
        Assert.Contains(web.Warnings, w => w.RuleId == "evidence.test-change");
    }

    [Fact]
    public void Python_test_that_only_loses_lines_proves_nothing_and_is_rejected()
    {
        Single(PythonTests("dotnet test", Test("tests/tools/test_report.py", added: 0, removed: 3)), "evidence.test-change");
    }

    [Fact]
    public void Refactor_label_set_on_the_task_needs_no_failing_test_and_is_named()
    {
        var evidence = GoodEvidence() with { Labels = ["Refactor"] };

        var decision = Run(WithBase(BaseTestOutcome.PassesOnBase, evidence));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Contains(decision.Warnings, w => w.RuleId == "evidence.test-change" && w.Message.Contains(MergeGate.RefactorLabel));
        // Triage alone grants nothing: a triage note that says refactor does not exempt the task.
        var triage = new TriageResult(TriageLabel.AgentReady, "a refactor, no behaviour change", ["works"], RiskLevel.Low);
        Single(Run(WithBase(BaseTestOutcome.PassesOnBase, GoodEvidence() with { Triage = triage })), "evidence.test-change");
    }

    [Fact]
    public void Css_only_change_needs_no_test_change()
    {
        var decision = Run(Clean([Source("src/App/wwwroot/site.css"), Source("src/App/wwwroot/panel.css")]));

        Assert.DoesNotContain("evidence.test-change", Rules(decision));
    }

    [Theory]
    [InlineData("scss")]
    [InlineData("sass")]
    [InlineData("less")]
    public void Stylesheet_only_change_needs_no_test_change(string extension)
    {
        var decision = Run(Clean([Source($"src/App/styles/site.{extension}"), Source($"src/App/styles/panel.{extension.ToUpperInvariant()}")]));

        Assert.DoesNotContain("evidence.test-change", Rules(decision));
    }

    [Theory]
    [InlineData("scss")]
    [InlineData("sass")]
    [InlineData("less")]
    public void Stylesheet_rename_to_a_stylesheet_needs_no_test_change(string extension)
    {
        var rename = new FileChange($"src/App/styles/site.{extension}", FileChangeKind.Renamed, 0, 0, OldPath: "src/App/styles/old.css");

        Assert.DoesNotContain("evidence.test-change", Rules(Run(Clean([rename]))));
    }

    [Fact]
    public void Code_renamed_to_a_stylesheet_still_needs_a_test_change()
    {
        var rename = new FileChange("src/App/styles/site.scss", FileChangeKind.Renamed, 0, 0, OldPath: "src/App/Service.cs");

        Single(Run(Clean([rename])), "evidence.test-change");
    }

    [Fact]
    public void Code_next_to_a_stylesheet_in_scss_still_needs_a_test_change()
    {
        Single(Run(Clean([Source(), Source("src/App/styles/site.scss")])), "evidence.test-change");
    }

    [Fact]
    public void Doc_only_change_also_mixed_with_css_needs_no_test_change()
    {
        FileChange[] docs = [Source("README.md"), Source("docs/design/mockup.html")];

        Assert.DoesNotContain("evidence.test-change", Rules(Run(Clean(docs))));
        Assert.DoesNotContain("evidence.test-change", Rules(Run(Clean([.. docs, Source("src/App/wwwroot/site.css")]))));
    }

    [Fact]
    public void Code_next_to_css_and_docs_still_needs_a_test_change()
    {
        Single(Run(Clean([Source(), Source("src/App/wwwroot/site.css"), Source("README.md")])), "evidence.test-change");
    }

    [Fact]
    public void Source_change_with_only_a_deleted_test_does_not_count_as_test_change()
    {
        var decision = Run(Clean([Source(), new("tests/App.Tests/OldTests.cs", FileChangeKind.Deleted, 0, 5)]));

        Assert.Contains("evidence.test-change", Rules(decision));
        Assert.Contains("tests.deleted", Rules(decision));
    }

    [Fact]
    public void Test_only_change_passes()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean([Test()])).Outcome);
    }

    private static readonly AutopilotConfig DocsWritable = Config with { WritablePaths = ["src/**", "tests/**", "docs/**", "*.md"] };

    private static FileChange Doc(string path) => new(path, FileChangeKind.Added, 40, 0);

    [Fact]
    public void Docs_only_change_needs_no_test_change()
    {
        var decision = Run(Clean([Doc("docs/AUDIT.md")]), DocsWritable);

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void Root_readme_only_change_needs_no_test_change()
    {
        var decision = Run(Clean([new FileChange("README.md", FileChangeKind.Modified, 3, 1)]), DocsWritable);

        Assert.DoesNotContain("evidence.test-change", Rules(decision));
        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void Code_and_docs_without_a_test_change_is_rejected()
    {
        Single(Run(Clean([Source(), Doc("docs/AUDIT.md")]), DocsWritable), "evidence.test-change");
    }

    [Fact]
    public void Code_and_test_change_passes_with_docs()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean([Source(), Test(), Doc("docs/AUDIT.md")]), DocsWritable).Outcome);
    }

    [Fact]
    public void Doc_paths_from_config_decide_what_documentation_is()
    {
        var config = DocsWritable with { Gate = DocsWritable.Gate with { DocPaths = ["notes/**"] }, WritablePaths = ["src/**", "tests/**", "docs/**", "notes/**"] };

        // docs/ is code under this config, notes/ is documentation.
        Single(Run(Clean([Doc("docs/AUDIT.md")]), config), "evidence.test-change");
        Assert.Equal(GateOutcome.Passed, Run(Clean([Doc("notes/AUDIT.txt")]), config).Outcome);
    }

    [Fact]
    public void Docs_do_not_count_toward_the_size_limits()
    {
        var config = DocsWritable with { Gate = DocsWritable.Gate with { MaxSourceLinesChanged = 10, MaxFilesChanged = 1 } };

        Assert.Equal(GateOutcome.Passed, Run(Clean([Source(added: 5, removed: 0), Test(), Doc("docs/AUDIT.md"), Doc("docs/OTHER.md")]), config).Outcome);
    }

    [Fact]
    public void Generated_migration_files_skip_the_size_limits_but_still_hit_risk_paths_and_show_on_their_own_line()
    {
        var designer = new FileChange("src/X/Migrations/20261201_Add.Designer.cs", FileChangeKind.Added, 2000, 0);
        var snapshot = new FileChange("src/X/Migrations/XModelSnapshot.cs", FileChangeKind.Modified, 30, 10);
        var config = Config with { WritablePaths = ["**"], Gate = Config.Gate with { MaxSourceLinesChanged = 600, MaxFilesChanged = 2 } };
        var input = Clean([Source("src/X/Service.cs", 400, 0), designer, snapshot, Test()]);

        var decision = Run(input, config);
        Assert.Equal(GateOutcome.Passed, decision.Outcome);

        var report = Autopilot.Core.Local.GateReport.Create(input, decision, config);
        Assert.Equal(400, report.SourceLinesChanged);
        Assert.Equal(2040, report.GeneratedLinesChanged);
        Assert.Contains("| Lines changed in generated files | 2,040 |", report.FactsTable(), StringComparison.Ordinal);

        // A project value replaces the default: then the designer counts.
        var narrowed = config with { Gate = config.Gate with { GeneratedPaths = ["gen/**"] } };
        Single(Run(input, narrowed), "scope.source-lines");

        // Generated files still match riskPaths, so a person still reviews the change.
        var risky = Run(input, config with { RiskPaths = ["**/Migrations/**"] });
        var finding = Single(risky, "paths.risk");
        Assert.True(finding.HighRisk);
        Assert.Contains("20261201_Add.Designer.cs", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tasks_own_mockup_does_not_count_even_when_doc_paths_are_narrowed()
    {
        var config = Config with { Gate = Config.Gate with { DocPaths = ["notes/**"] }, WritablePaths = ["src/**", "tests/**", "docs/**"] };
        var mockup = new FileChange("docs/design/task-42-mockup.html", FileChangeKind.Added, 310, 0);

        Assert.Equal(GateOutcome.Passed, Run(Clean([Source(), Test(), mockup]), config).Outcome);

        // Another task's mockup is not the harness's file for this task: it counts.
        var other = new FileChange("docs/design/task-43-mockup.html", FileChangeKind.Added, 310, 0);
        Single(Run(Clean([Source(), Test(), other]), config), "scope.source-lines");
    }

    [Fact]
    public void The_source_lines_message_lists_each_counted_file_with_its_lines()
    {
        var finding = Single(Run(Clean([Source("src/Big.cs", 200, 0), Source("src/Small.cs", 20, 5), Test(), Doc("docs/AUDIT.md")])), "scope.source-lines");

        Assert.Contains("src/Big.cs 200, src/Small.cs 25", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AUDIT", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Test_change_not_required_when_disabled()
    {
        var config = Config with { Gate = Config.Gate with { RequireTestChange = false } };

        Assert.Equal(GateOutcome.Passed, MergeGate.Evaluate(Clean([Source()]), config).Outcome);
    }

    // ---------- tests.budget ----------

    [Fact]
    public void Test_lines_over_the_budget_warn_and_the_gate_still_passes()
    {
        var input = Clean([Source(), Test(added: 300), Test("tests/App.Tests/OtherTests.cs", added: 101)]);

        var decision = Run(input);

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Empty(decision.Findings);
        var warning = Assert.Single(decision.Warnings);
        Assert.Equal("tests.budget", warning.RuleId);
        Assert.Contains("401", warning.Message);
        Assert.Contains("400", warning.Message);
        Assert.Contains("Extend existing tests", warning.Message);
        Assert.Empty(Run(input, Config with { Gate = Config.Gate with { MaxTestLinesAdded = 0 } }).Warnings);
    }

    [Fact]
    public void Test_lines_within_the_budget_give_no_warning()
    {
        // Source lines do not count toward the test budget.
        Assert.Empty(Run(Clean([Source(added: 100), Test(added: 400)])).Warnings);
    }

    // ---------- all findings ----------

    [Fact]
    public void All_findings_are_collected_at_once()
    {
        var changes = new List<FileChange>
        {
            new("src/App/App.csproj", FileChangeKind.Modified, 200, 0),
            new(".autopilot/autopilot.json", FileChangeKind.Modified, 1, 1),
            new("tests/App.Tests/ATests.cs", FileChangeKind.Deleted, 0, 400),
        };
        changes.AddRange(Enumerable.Range(1, 5).Select(i => new FileChange($"lib/F{i}.cs", FileChangeKind.Added, 1, 0)));
        var tests = new TestFacts(false, false, 10, 8, 1, "bad");
        var evidence = new Evidence("", null, null, null);

        var decision = Run(new GateInput(changes, tests, evidence));

        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        Assert.True(decision.HighRisk);
        string[] expected =
        [
            "scope.files", "scope.source-lines",
            "paths.allowed", "paths.protected", "paths.risk",
            "tests.build", "tests.pass", "tests.count", "tests.skips", "tests.deleted",
            "evidence.work-item", "evidence.triage", "evidence.self-review", "evidence.review", "evidence.test-change",
        ];
        Assert.Equal(expected.Order(), Rules(decision).Order());
        Assert.All(decision.Findings, f => Assert.False(string.IsNullOrWhiteSpace(f.Message)));
    }

    // ---------- new rules: binary files, TRX counts, added test lines, build files ----------

    [Fact]
    public void Binary_file_is_rejected_as_high_risk()
    {
        var decision = Run(Clean([Source(), Test(), new("src/App/logo.png", FileChangeKind.Added, 0, 0, Binary: true)]));

        var finding = Single(decision, "scope.binary");
        Assert.True(finding.HighRisk);
        Assert.Contains("src/App/logo.png", finding.Message);
    }

    [Fact]
    public void Symlink_change_is_high_risk_and_named()
    {
        var decision = Run(Clean([Source(), Test(), new("src/App/link", FileChangeKind.Added, 1, 0, IsSymlink: true)]));

        var finding = Single(decision, "paths.symlink");
        Assert.True(finding.HighRisk);
        Assert.Contains("src/App/link", finding.Message);
        Assert.DoesNotContain("paths.submodule", Rules(decision));
    }

    [Fact]
    public void Submodule_change_is_high_risk_and_named()
    {
        var decision = Run(Clean([Source(), Test(), new("src/App/lib", FileChangeKind.Modified, 1, 1, IsSubmodule: true)]));

        var finding = Single(decision, "paths.submodule");
        Assert.True(finding.HighRisk);
        Assert.Contains("src/App/lib", finding.Message);
        Assert.DoesNotContain("paths.symlink", Rules(decision));
    }

    [Fact]
    public void No_symlink_or_submodule_finding_without_the_flags()
    {
        var decision = Run(Clean([Source(), Test()]));

        Assert.DoesNotContain("paths.symlink", Rules(decision));
        Assert.DoesNotContain("paths.submodule", Rules(decision));
    }

    [Fact]
    public void Unknown_test_counts_are_a_warning_not_a_rejection()
    {
        var decision = Run(Clean(tests: GoodTests() with { TestCountsKnown = false }));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Empty(decision.Findings);
        var warning = Assert.Single(decision.Warnings);
        Assert.Equal("tests.count", warning.RuleId);
        Assert.Contains("test count unknown", warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Unknown_test_counts_still_reject_a_failing_build_or_tests()
    {
        var decision = Run(Clean(tests: GoodTests() with { TestCountsKnown = false, BuildSucceeded = false, TestsSucceeded = false }));

        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        Assert.Contains("tests.build", Rules(decision));
        Assert.Contains("tests.pass", Rules(decision));
        Assert.DoesNotContain("tests.count", Rules(decision));
        Assert.Contains(decision.Warnings, w => w.RuleId == "tests.count");
    }

    [Fact]
    public void Unknown_test_counts_still_require_a_changed_test()
    {
        var decision = Run(Clean([Source()], tests: GoodTests() with { TestCountsKnown = false }));

        Assert.Contains("evidence.test-change", Rules(decision));
    }

    [Fact]
    public void Known_test_counts_with_a_drop_are_rejected()
    {
        var decision = Run(Clean(tests: GoodTests() with { TestCountBefore = 10, TestCountAfter = 9 }));

        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        Assert.Contains("tests.count", Rules(decision));
        Assert.Empty(decision.Warnings);
    }

    private static TestFacts DroppedWithNames(int removed, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null)
    {
        var kept = Enumerable.Range(0, 3).Select(i => $"Ns.Kept.Test{i}").ToList();
        var gone = Enumerable.Range(0, removed).Select(i => $"Ns.Duplicate.Test{i:00}").ToList();
        return GoodTests() with
        {
            TestCountBefore = kept.Count + removed,
            TestCountAfter = kept.Count,
            TestNamesBefore = before ?? [.. kept, .. gone],
            TestNamesAfter = after ?? kept,
        };
    }

    private static Evidence Labelled(params string[] labels) => GoodEvidence() with { Labels = labels };

    [Fact]
    public void Test_count_drop_without_the_consolidation_label_is_rejected()
    {
        var decision = Run(Clean(tests: DroppedWithNames(2), evidence: Labelled("proposal")));

        Assert.Contains("tests.count", Rules(decision));
        Assert.Empty(decision.Warnings);
    }

    [Theory]
    [InlineData("consolidation")]
    [InlineData("Consolidation")]
    public void Test_count_drop_with_the_consolidation_label_is_a_warning_naming_every_removed_test(string label)
    {
        var decision = Run(Clean(tests: DroppedWithNames(14), evidence: Labelled("proposal", label)));

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Empty(decision.Findings);
        var warning = Assert.Single(decision.Warnings, w => w.RuleId == "tests.count");
        for (var i = 0; i < 14; i++)
        {
            Assert.Contains($"Ns.Duplicate.Test{i:00}", warning.Message);
        }

        Assert.DoesNotContain("Ns.Kept", warning.Message);
        Assert.DoesNotContain("more", warning.Message);
    }

    [Fact]
    public void Test_count_drop_with_the_label_stays_rejected_when_the_names_cannot_be_read()
    {
        var facts = DroppedWithNames(2) with { TestNamesBefore = null };

        var decision = Run(Clean(tests: facts, evidence: Labelled("consolidation")));

        Assert.Contains("tests.count", Rules(decision));
        Assert.Empty(decision.Warnings);
        Assert.Contains("tests.count", Rules(Run(Clean(tests: DroppedWithNames(2) with { TestNamesAfter = null }, evidence: Labelled("consolidation")))));
    }

    [Fact]
    public void The_consolidation_label_changes_no_other_rule()
    {
        var facts = DroppedWithNames(2) with { BuildSucceeded = false, TestsSucceeded = false, SkipsAdded = 1 };
        var changes = new List<FileChange> { Source(), new("tests/Old/DuplicateTests.cs", FileChangeKind.Deleted, 0, 40) };

        var plain = Run(Clean(changes, facts, Labelled()));
        var labelled = Run(Clean(changes, facts, Labelled("consolidation")));

        Assert.Contains("tests.count", Rules(plain));
        Assert.Equal(Rules(plain).Where(r => r != "tests.count"), Rules(labelled));
        Assert.Contains("tests.deleted", Rules(labelled));
        Assert.Contains("tests.build", Rules(labelled));
        Assert.Contains("tests.pass", Rules(labelled));
        Assert.Contains("tests.skips", Rules(labelled));
    }

    [Fact]
    public void Test_change_with_only_removed_lines_does_not_count()
    {
        Single(Run(Clean([Source(), Test(added: 0, removed: 4)])), "evidence.test-change");
    }

    [Fact]
    public void Test_change_with_one_added_line_counts()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean([Source(), Test(added: 1, removed: 0)])).Outcome);
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("src/App/Custom.targets")]
    [InlineData("build/deep/Shared.props")]
    public void Props_and_targets_files_are_risk_paths_by_default(string path)
    {
        var config = Config with { WritablePaths = ["**"] };
        var decision = Run(Clean([Source(), Test(), new(path, FileChangeKind.Modified, 1, 0)]), config);

        Assert.True(Single(decision, "paths.risk").HighRisk);
    }

    // ---------- scope.task-paths ----------

    private static Evidence EvidenceWithTaskPaths(params string[] taskPaths) => GoodEvidence() with
    {
        Triage = new TriageResult(TriageLabel.AgentReady, "clear", ["works"], RiskLevel.Low, TaskPaths: taskPaths),
    };

    [Fact]
    public void Change_outside_the_task_paths_is_rejected_and_names_them()
    {
        var decision = Run(Clean([new FileChange("docs/AUDIT.md", FileChangeKind.Added, 40, 0), Source()], evidence: EvidenceWithTaskPaths("docs/AUDIT.md")));

        var finding = Single(decision, "scope.task-paths");
        Assert.Contains("src/App/Service.cs", finding.Message);
        Assert.Contains("docs/AUDIT.md", finding.Message);
    }

    [Fact]
    public void Change_inside_the_task_paths_passes()
    {
        var decision = Run(Clean([new FileChange("docs/AUDIT.md", FileChangeKind.Added, 40, 0), Test()], evidence: EvidenceWithTaskPaths("docs/AUDIT.md", "tests/**")),
            new AutopilotConfig { WritablePaths = ["src/**", "tests/**", "docs/**"] });

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void An_exclusion_in_the_task_paths_takes_its_matches_back()
    {
        var config = new AutopilotConfig { WritablePaths = ["src/**", "tests/**"] };
        var evidence = EvidenceWithTaskPaths("src/Core/**", "tests/**", "!**/*Auth*.cs");

        var inside = Run(Clean([new FileChange("src/Core/Foo.cs", FileChangeKind.Modified, 5, 1), Test()], evidence: evidence), config);
        var outside = Run(Clean([new FileChange("src/Core/AuthHelper.cs", FileChangeKind.Modified, 5, 1), Test()], evidence: evidence), config);

        Assert.DoesNotContain(inside.Findings, f => f.RuleId == "scope.task-paths");
        Assert.Contains("src/Core/AuthHelper.cs", Single(outside, "scope.task-paths").Message);
    }

    [Fact]
    public void Task_paths_also_check_the_old_path_of_a_rename()
    {
        var rename = new FileChange("docs/AUDIT.md", FileChangeKind.Renamed, 0, 0, "src/App/Old.cs");

        var decision = Run(Clean([rename], evidence: EvidenceWithTaskPaths("docs/AUDIT.md")));

        Assert.Contains("src/App/Old.cs", Single(decision, "scope.task-paths").Message);
    }

    [Fact]
    public void No_task_paths_means_no_extra_limit()
    {
        Assert.Equal(GateOutcome.Passed, Run(Clean()).Outcome);
        Assert.Equal(GateOutcome.Passed, Run(Clean(evidence: EvidenceWithTaskPaths())).Outcome);
    }

    [Fact]
    public void The_mockup_the_spec_step_commits_for_this_task_is_inside_the_task_paths()
    {
        // GoodEvidence is task 42: its Spec step commits docs/design/task-42-mockup.html (task 856).
        var mockup = new FileChange(Autopilot.Core.Spec.SpecSection.MockupPath("42"), FileChangeKind.Added, 80, 0);

        var decision = Run(Clean([Source(), Test(), mockup], evidence: EvidenceWithTaskPaths("src/**", "tests/**")),
            new AutopilotConfig { WritablePaths = ["src/**", "tests/**", "docs/**"] });

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void Another_tasks_mockup_is_still_outside_the_task_paths()
    {
        var other = new FileChange(Autopilot.Core.Spec.SpecSection.MockupPath("43"), FileChangeKind.Added, 80, 0);

        var decision = Run(Clean([Source(), Test(), other], evidence: EvidenceWithTaskPaths("src/**", "tests/**")),
            new AutopilotConfig { WritablePaths = ["src/**", "tests/**", "docs/**"] });

        Assert.Contains("docs/design/task-43-mockup.html", Single(decision, "scope.task-paths").Message);
    }

    [Theory]
    [InlineData("docs/design/task-42-mockup.html", "42", true)]
    [InlineData(@"docs\design\task-42-mockup.html", "42", true)]
    [InlineData("docs/design/task-42-mockup.html", "4", false)]
    [InlineData("docs/design/task-142-mockup.html", "42", false)]
    [InlineData("docs/design/task-42-mockup.html", "*", false)]
    [InlineData("docs/design/task-42-mockup.html", "", false)]
    [InlineData("docs/design/task-42-mockup.html", null, false)]
    public void Own_mockup_is_only_the_exact_path_of_this_tasks_id(string path, string? id, bool expected) =>
        Assert.Equal(expected, TaskScope.IsOwnMockup(path, id));
}
