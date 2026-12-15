using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;
using Xunit;

namespace Autopilot.Core.Tests;

public sealed class AtReportingTests
{
    private const string Diff = "diff --git a/tests/X.cs b/tests/X.cs\n+public void Real_test_name() { }\n";

    private static readonly WorkItem Item = new("1", "Title", "Story.\n\n## Acceptance tests\n\n- first holds\n- second holds\n", []);

    private static readonly TriageResult Triage = new(TriageLabel.AgentReady, "ok", ["x"], RiskLevel.Low);

    private static AgentRunResult Run(string json) =>
        new(true, json, null, 1, new TokenUsage(0, 0, 0, 0), TimeSpan.Zero, null, null);

    [Fact]
    public void The_implementer_prompt_asks_for_a_status_per_acceptance_test()
    {
        var prompt = PromptLibrary.ImplementerPrompt(Item, Triage, ["src/**"], new CommandsConfig());

        Assert.Contains("acceptanceTestResults", prompt, StringComparison.Ordinal);
        foreach (var status in new[] { "`passed`", "`failed`", "`manual`", "`not-covered`" })
        {
            Assert.Contains(status, prompt, StringComparison.Ordinal);
        }

        Assert.Contains("name of that test", prompt, StringComparison.Ordinal);
        Assert.Contains("reason", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_reviewer_prompt_asks_to_confirm_or_correct_each_status()
    {
        var prompt = PromptLibrary.ReviewerPrompt(Item, Triage, Diff);

        Assert.Contains("confirm or correct the status of each acceptance test", prompt, StringComparison.Ordinal);
        Assert.Contains("acceptanceTestResults", prompt, StringComparison.Ordinal);
        Assert.Contains("does not exist", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void A_task_without_acceptance_tests_gets_no_status_instructions()
    {
        var plain = new WorkItem("2", "Plain", "No tests here.", []);

        Assert.DoesNotContain("acceptanceTestResults", PromptLibrary.ImplementerPrompt(plain, Triage, ["src/**"], new CommandsConfig()), StringComparison.Ordinal);
        Assert.DoesNotContain("acceptanceTestResults", PromptLibrary.ReviewerPrompt(plain, Triage, Diff), StringComparison.Ordinal);
        Assert.Null(AtVerifier.Resolve([], null, null, Diff, _ => true));
    }

    [Fact]
    public void The_parsers_read_every_status()
    {
        const string results = """
            "acceptanceTestResults": [
              {"acceptanceTest": "a", "status": "passed", "detail": "T1"},
              {"acceptanceTest": "b", "status": "failed", "detail": "T2"},
              {"acceptanceTest": "c", "status": "manual", "detail": "needs a person"},
              {"acceptanceTest": "d", "status": "not-covered"}
            ]
            """;
        OutputParser.TryParseSelfReview(Run("{\"summary\":\"s\",\"testsThatProveIt\":[],\"doubts\":[]," + results + "}"), out var self, out _);
        OutputParser.TryParseReview(Run("{\"verdict\":\"approve\",\"findings\":[]," + results + "}"), out var review, out _);

        foreach (var list in new[] { self!.AcceptanceTestResults!, review!.AcceptanceTestResults! })
        {
            Assert.Equal([AtStatus.Passed, AtStatus.Failed, AtStatus.Manual, AtStatus.NotCovered], list.Select(r => r.Status));
            Assert.Equal("T1", list[0].Detail);
            Assert.Equal("needs a person", list[2].Detail);
        }
    }

    [Fact]
    public void A_self_review_without_statuses_has_none()
    {
        OutputParser.TryParseSelfReview(Run("{\"summary\":\"s\",\"testsThatProveIt\":[],\"doubts\":[]}"), out var self, out _);

        Assert.Null(self!.AcceptanceTestResults);
    }

    [Fact]
    public void An_invented_passed_is_rejected_and_becomes_not_covered()
    {
        var self = new SelfReview("s", [], [], [new AtResult("first holds", AtStatus.Passed, "Invented_test")]);

        var results = AtVerifier.Resolve(["first holds"], self, null, Diff, _ => false)!;

        var result = Assert.Single(results);
        Assert.Equal(AtStatus.NotCovered, result.Status);
        Assert.Contains("Invented_test", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_passed_whose_test_is_in_the_diff_or_the_repo_stays_passed()
    {
        var inDiff = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, "Tests.Real_test_name"), Diff, _ => false);
        var inRepo = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, "Old_test(int x)"), Diff, name => name == "Old_test");

        Assert.Equal(AtStatus.Passed, inDiff.Status);
        Assert.Equal(AtStatus.Passed, inRepo.Status);
    }

    // Details the reviewer wrote on real runs: the test name is followed by prose, a full stop or a second name.
    [Theory]
    [InlineData("InboxPageTests.No_card_shows_more_than_one_primary covers paused (with and without an account problem), schedule and sync. Passed locally.", "No_card_shows_more_than_one_primary")]
    [InlineData("InboxPageTests.Inbox_js_has_no_old_button_classes. Passed.", "Inbox_js_has_no_old_button_classes")]
    [InlineData("PoolButtonRulesTests.A_queue_row_has_one_bt_action, plus the existing PoolQueueRowTests (both passed)", "A_queue_row_has_one_bt_action")]
    [InlineData("OldButtonClassGuardTests.First_guard and The_second_guard both pass. They miss a helper (see finding).", "The_second_guard")]
    [InlineData("PromptTests.ParsesEveryStatus passed.", "ParsesEveryStatus")]
    [InlineData("PanelTests.Each_tab_shows_one_bar, PanelTests.The_task_tab_has_no_action_row, SharedTaskPanelTests (bar counts)", "Each_tab_shows_one_bar")]
    public void A_passed_whose_detail_names_an_existing_test_among_prose_stays_passed(string detail, string existingTest)
    {
        var result = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, detail), Diff, name => name == existingTest);

        Assert.Equal(AtStatus.Passed, result.Status);
    }

    private static readonly IReadOnlyList<Autopilot.Core.Facts.ReportedTest> JestRun =
    [
        new("FooComponent says the page could not be loaded when the read fails, and logs nothing", "says the page could not be loaded when the read fails, and logs nothing", false),
        new("FooComponent should show the item and log nothing when its details cannot be read", "should show the item and log nothing when its details cannot be read", true),
    ];

    // Jest test names are sentences: the details the reviewer wrote on real runs cite them as Jest prints them.
    [Theory]
    [InlineData("FooComponent > says the page could not be loaded when the read fails, and logs nothing (gate Jest run: 2/2 passed in libs/foo)")]
    [InlineData("foo.component.spec.ts 'says the page could not be loaded when the read fails, and logs nothing'. It checks that nothing is logged.")]
    public void A_passed_cited_by_its_jest_test_name_is_found_in_the_source(string detail)
    {
        const string source = "describe('FooComponent', () => { it('says the page could not be loaded when the read fails, and logs nothing', () => {}); });";

        var result = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, detail), source, _ => false);

        Assert.Equal(AtStatus.Passed, result.Status);
    }

    [Fact]
    public void A_jest_test_name_that_is_nowhere_stays_not_covered()
    {
        var result = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, "FooComponent > invents a test that nobody wrote (1/1 passed)"), Diff, _ => false);

        Assert.Equal(AtStatus.NotCovered, result.Status);
    }

    [Fact]
    public void A_passed_whose_detail_names_a_test_of_the_gate_report_that_passed_is_covered()
    {
        var result = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, "FooComponent > says the page could not be loaded when the read fails, and logs nothing (2/2 passed)"), Diff, _ => false, JestRun);

        Assert.Equal(AtStatus.Passed, result.Status);
    }

    [Fact]
    public void The_status_must_be_the_one_the_report_has_for_the_test()
    {
        const string detail = "'should show the item and log nothing when its details cannot be read'";

        var passed = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, detail), Diff, _ => false, JestRun);
        var failed = AtVerifier.Verify("a", new AtResult("a", AtStatus.Failed, detail), Diff, _ => false, JestRun);

        Assert.Equal(AtStatus.NotCovered, passed.Status);
        Assert.Equal(AtStatus.Failed, failed.Status);
    }

    [Fact]
    public void Resolve_with_the_gate_report_turns_a_not_covered_into_passed()
    {
        var review = new ReviewResult(ReviewVerdict.Approve, [], [new AtResult("first", AtStatus.Passed, "FooComponent > says the page could not be loaded when the read fails, and logs nothing (2/2 passed)")]);

        var before = AtVerifier.Resolve(["first"], null, review, Diff, _ => false)!;
        var after = AtVerifier.Resolve(["first"], null, review, Diff, _ => false, JestRun)!;

        Assert.Equal(AtStatus.NotCovered, before[0].Status);
        Assert.Equal(AtStatus.Passed, after[0].Status);
    }

    [Fact]
    public void A_title_that_is_too_short_to_tell_tests_apart_is_not_matched_in_the_report()
    {
        IReadOnlyList<Autopilot.Core.Facts.ReportedTest> ran = [new("a b", "b", false)];

        var result = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, "the b test passed"), Diff, _ => false, ran);

        Assert.Equal(AtStatus.NotCovered, result.Status);
    }

    [Fact]
    public void Prose_words_in_a_detail_do_not_count_as_a_test_name()
    {
        // Only "Invented_test" looks like a test, and it does not exist; "Passed", "inbox.js" and "a.bt" are in every repo.
        const string detail = "Invented_test. Checked inbox.js and no `a.bt` in any card. Passed.";

        var result = AtVerifier.Verify("a", new AtResult("a", AtStatus.Passed, detail), Diff, name => name != "Invented_test");

        Assert.Equal(AtStatus.NotCovered, result.Status);
    }

    [Fact]
    public void The_repo_lookup_finds_a_test_in_a_source_file()
    {
        var root = Path.Combine(Path.GetTempPath(), "at-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        File.WriteAllText(Path.Combine(root, "tests", "A.cs"), "public void On_disk_test() { }");
        try
        {
            var lookup = AtVerifier.RepoLookup(root);

            Assert.True(lookup("On_disk_test"));
            Assert.False(lookup("Not_there"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void The_reviewer_status_wins_over_the_implementer_and_each_status_is_kept()
    {
        var self = new SelfReview("s", [], [],
        [
            new AtResult("first holds", AtStatus.Passed, "Real_test_name"),
            new AtResult("second holds", AtStatus.Manual, "outside system"),
        ]);
        var review = new ReviewResult(ReviewVerdict.Approve, [], [new AtResult("first holds", AtStatus.Failed, "Real_test_name")]);

        var results = AtVerifier.Resolve(["first holds", "second holds"], self, review, Diff, _ => false)!;

        Assert.Equal(AtStatus.Failed, results[0].Status);
        Assert.Equal(AtStatus.Manual, results[1].Status);
        Assert.Equal("outside system", results[1].Detail);
    }

    [Fact]
    public void A_reviewer_entry_that_is_not_covered_gives_way_to_a_covered_implementer_entry()
    {
        var self = new SelfReview("s", [], [],
        [
            new AtResult("first holds", AtStatus.Passed, "Real_test_name"),
            new AtResult("second holds", AtStatus.Passed, "Missing_test"),
        ]);
        var review = new ReviewResult(ReviewVerdict.Approve, [],
        [
            new AtResult("first holds", AtStatus.Passed, null),
            new AtResult("second holds", AtStatus.Passed, "Gone_test"),
        ]);

        var results = AtVerifier.Resolve(["first holds", "second holds"], self, review, Diff, name => name == "Real_test_name")!;

        Assert.Equal(AtStatus.Passed, results[0].Status);
        Assert.Equal("Real_test_name", results[0].Detail);
        Assert.Equal(AtStatus.NotCovered, results[1].Status);
    }

    [Fact]
    public void An_acceptance_test_nobody_reported_and_a_manual_without_reason_are_not_covered()
    {
        var self = new SelfReview("s", [], [], [new AtResult("first holds", AtStatus.Manual, null)]);

        var results = AtVerifier.Resolve(["first holds", "second holds"], self, null, Diff, _ => true)!;

        Assert.All(results, r => Assert.Equal(AtStatus.NotCovered, r.Status));
    }
}
