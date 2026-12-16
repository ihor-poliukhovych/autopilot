using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tests.Gate;

/// <summary>A base commit whose own tests fail is a warning with the count and the names, in the log, gate.json, REJECTED.md and the draft (ADR 0162).</summary>
public sealed class BaseRedTests
{
    private static readonly Evidence NoEvidence = new("001", null, null, null);

    private static GateInput Input(BaseRedFact? red) => new(
        [new FileChange("src/A.cs", FileChangeKind.Modified, 3, 1), new FileChange("tests/ATests.cs", FileChangeKind.Modified, 3, 0)],
        new TestFacts(true, true, 10, 11, 0, "log") { BaseRed = red },
        NoEvidence);

    [Fact]
    public void A_red_base_is_a_baseRed_warning_with_count_and_names_and_does_not_reject_the_change()
    {
        var config = new AutopilotConfig();
        var red = new BaseRedFact("96321f06be6f0000", 23, ["VocabularyDocTests.A", "RedTestStepTests.B"]);
        var input = Input(red);

        var decision = MergeGate.Evaluate(input, config);

        var warning = Assert.Single(decision.Warnings, w => w.RuleId == "baseRed");
        Assert.Contains("the base is red: 23 tests", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VocabularyDocTests.A, RedTestStepTests.B", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(decision.Findings, f => f.RuleId.StartsWith("tests.", StringComparison.Ordinal));

        var report = GateReport.Create(input, decision, config);
        using var json = JsonDocument.Parse(report.ToJson());
        Assert.Equal(23, json.RootElement.GetProperty("baseRed").GetProperty("count").GetInt32());
        Assert.Contains(json.RootElement.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("ruleId").GetString() == "baseRed");
        Assert.Contains("| Base commit | the base is red: 23 tests", report.FactsTable(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_green_base_has_no_baseRed_warning_and_no_row()
    {
        var config = new AutopilotConfig();
        var input = Input(null);
        var decision = MergeGate.Evaluate(input, config);
        var report = GateReport.Create(input, decision, config);

        Assert.DoesNotContain(decision.Warnings, w => w.RuleId == "baseRed");
        Assert.DoesNotContain("baseRed", report.ToJson(), StringComparison.Ordinal);
        Assert.DoesNotContain("the base is red", report.FactsTable(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_message_says_one_test_and_cuts_a_long_list()
    {
        Assert.Equal("the base is red: 1 test (A.B)", new BaseRedFact("c", 1, ["A.B"]).Message);
        var many = new BaseRedFact("c", 13, [.. Enumerable.Range(1, 13).Select(i => $"T{i:00}")]).Message;
        Assert.Contains("T10", many, StringComparison.Ordinal);
        Assert.DoesNotContain("T11", many, StringComparison.Ordinal);
        Assert.EndsWith("and 3 more)", many, StringComparison.Ordinal);
    }

    [Fact]
    public void A_test_that_passes_only_on_a_rerun_in_three_runs_gets_one_fix_task_until_it_is_closed()
    {
        var folder = Path.Combine(Path.GetTempPath(), "flaky-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FlakyTestStore(folder);
            var at = DateTimeOffset.UtcNow;
            var filed = new List<string>();
            var open = new HashSet<string>();
            string? File(string test)
            {
                var id = (100 + filed.Count).ToString();
                filed.Add(test);
                open.Add(id);
                return id;
            }

            IReadOnlyList<string> Run(string task, params string[] tests) => store.Record(tests, task, at, open.Contains, File);

            Assert.Empty(Run("1", "A.One", "A.One"));
            Assert.Empty(Run("2", "A.One", "B.Two"));
            Assert.Equal(["A.One"], Run("3", "A.One"));
            Assert.Empty(Run("4", "A.One"));
            Assert.Empty(Run("5", "A.One"));
            Assert.Equal(["A.One"], filed);
            Assert.Equal(5, store.CountOf("A.One"));
            Assert.Equal(1, store.CountOf("B.Two"));
            Assert.Equal(["1", "2", "3", "4", "5"], store.Runs().Select(r => r.TaskId).Order());

            open.Clear();
            Assert.Equal(["A.One"], Run("6", "A.One"));
            Assert.Equal(2, filed.Count);
            Assert.Empty(store.Record([], "7", at, open.Contains, File));
            Assert.DoesNotContain(store.Runs(), r => r.TaskId == "7");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void The_store_keeps_one_entry_per_base_commit_and_is_cleared_by_a_green_base()
    {
        var folder = Path.Combine(Path.GetTempPath(), "baseRed-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new BaseRedStore(folder);
            var at = DateTimeOffset.UtcNow;
            Assert.True(store.Raise(new BaseRedFact("abc", 2, ["X", "Y"]), "970", at));
            Assert.False(store.Raise(new BaseRedFact("ABC", 2, ["X", "Y"]), "993", at.AddMinutes(1)));
            Assert.True(store.Raise(new BaseRedFact("def", 1, ["Z"]), "993", at.AddMinutes(2)));

            var current = store.Current();
            Assert.Equal(["abc", "def"], current.Select(e => e.Commit));
            Assert.Equal("970", current[0].TaskId);

            store.ClearAll();
            Assert.Empty(store.Current());
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}
