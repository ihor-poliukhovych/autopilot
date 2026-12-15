using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 937 (ADR 0137): the triaged comment of the write-back, from the triage result to the connector.</summary>
public sealed class TriagedCommentTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly LocalTaskWorkItemSource _source;
    private readonly FakeConnector _tracker = new();
    private SyncWriteBackConfig _config = With(new WriteBackRule());

    private static readonly TriageResult Ready = new(TriageLabel.AgentReady, "Small change.", ["It returns 404"], RiskLevel.Low)
    {
        Understanding = "A missing item should answer 404, not 500.",
        Plan = ["Map the missing item to 404", "Add a test"],
        Testing = ["Request an unknown id and expect 404"],
    };

    public TriagedCommentTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _source = new LocalTaskWorkItemSource(_tasks, new TriageStore(Path.Combine(_temp, "repo"), Path.Combine(_temp, "data")));
        _tasks.Import(new TaskImport("42", "Fix the lookup", "body", [], false));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static SyncWriteBackConfig With(WriteBackRule triaged, string mode = WriteBackModes.On) =>
        new() { Mode = mode, Events = new Dictionary<string, WriteBackRule> { ["triaged"] = triaged } };

    private sealed class FakeConnector : ITrackerWriteBackConnector
    {
        public List<TrackerWriteBackAction> Actions { get; } = [];
        public int Failures { get; set; }
        public string Name => "azure-devops";

        public Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
        {
            if (Failures > 0)
            {
                Failures--;
                throw new InvalidOperationException("tracker is down");
            }

            // The connector posts a key once, as the real one does with its reference line.
            if (Actions.All(a => a.Key != action.Key))
            {
                Actions.Add(action);
            }

            return Task.FromResult<IReadOnlyList<string>>(["event comment"]);
        }
    }

    private TaskEventLog Log => TaskEventLog.For(_workspace, "shop");

    private SourceWriteBackAutomation Automation()
    {
        var service = new TrackerWriteBackService("shop", () => _config, n => _tasks.Get(n), () => _tracker,
            new SyncOutbox(Path.Combine(_temp, "outbox")), audit: (n, s, d) => _tasks.AppendHistory(n, "write-back", s, d));
        return new SourceWriteBackAutomation(Log, service, () => _config);
    }

    private async Task Triage(TriageResult result) => await _source.RecordTriageAsync("1", result, default);

    [Fact]
    public async Task An_empty_triaged_rule_writes_one_comment_with_the_understanding_the_plan_and_how_to_test()
    {
        await Triage(Ready);

        await Automation().RunAsync(default);
        await Automation().RunAsync(default);

        var action = Assert.Single(_tracker.Actions);
        Assert.Equal("triaged", action.Event);
        Assert.False(action.Signed);
        Assert.Equal(
            "How we understand the task:\nA missing item should answer 404, not 500.\n\n"
            + "What we plan to do:\nMap the missing item to 404\nAdd a test\n\n"
            + "How to test:\nRequest an unknown id and expect 404", action.Comment);
    }

    [Fact]
    public async Task A_local_record_stores_the_triage_and_the_history_and_writes_nothing_to_the_tracker()
    {
        await new LocalTriageRecordingSource(_source).RecordTriageAsync("1", Ready, default);

        await Automation().RunAsync(default);

        Assert.Empty(_tracker.Actions);
        Assert.DoesNotContain(Log.OfTask(1), e => e.Event == TaskEventNames.Triaged);
        var stored = await new TriageStore(Path.Combine(_temp, "repo"), Path.Combine(_temp, "data")).LoadAsync("1", default);
        Assert.Equal(TriageLabel.AgentReady, stored!.Label);
        Assert.Contains(_tasks.Show(1)!.History, h => h.Summary.Contains("recorded locally", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_built_in_text_has_no_mention_of_the_tool_an_agent_or_the_internals()
    {
        await Triage(Ready);
        await Automation().RunAsync(default);

        var text = Assert.Single(_tracker.Actions).Comment!;
        foreach (var word in new[] { "Autopilot", "agent", "pool", "budget", "inbox", "slot" })
        {
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_language_setting_changes_the_headings_and_an_unknown_language_is_refused_when_the_settings_load()
    {
        _config = _config with { Language = "pl" };
        await Triage(Ready);
        await Automation().RunAsync(default);

        Assert.StartsWith("Jak rozumiemy zadanie:", Assert.Single(_tracker.Actions).Comment, StringComparison.Ordinal);
        var problems = ConfigLoader.Validate(ConfigLoader.Parse("""{"sync":{"writeBack":{"mode":"on","language":"de","onlyVerdict":"x","events":{"triaged":{}}}}}"""));
        Assert.Contains(problems, p => p.Contains("sync.writeBack.language", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("sync.writeBack.onlyVerdict", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("events.triaged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_signature_is_the_first_line_and_none_adds_nothing()
    {
        _config = _config with { Signature = "Planning note" };
        await Triage(Ready);
        await Automation().RunAsync(default);

        Assert.StartsWith("Planning note\nHow we understand", Assert.Single(_tracker.Actions).Comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_of_the_rule_gets_every_placeholder_and_lists_become_one_line_per_item()
    {
        _config = With(new WriteBackRule { Comment = "{verdict}/{risk}|{understanding}|{plan}|{testing}|{acceptance}|{reason}" });
        await Triage(Ready);
        await Automation().RunAsync(default);

        Assert.Equal("agent-ready/low|A missing item should answer 404, not 500.|Map the missing item to 404\nAdd a test|Request an unknown id and expect 404|It returns 404|Small change.",
            Assert.Single(_tracker.Actions).Comment);
    }

    [Fact]
    public async Task A_result_without_the_new_fields_falls_back_to_the_reason_the_slices_and_the_acceptance_tests()
    {
        var old = new TriageResult(TriageLabel.AgentReady, "Add the 404 mapping.", ["It returns 404"], RiskLevel.Low)
        {
            Slices = [new TriageSlice("Map to 404", "d"), new TriageSlice("Cover it with a test", "d")],
        };
        await Triage(old);
        await Automation().RunAsync(default);

        var text = Assert.Single(_tracker.Actions).Comment!;
        Assert.Contains("How we understand the task:\nAdd the 404 mapping.", text, StringComparison.Ordinal);
        Assert.Contains("What we plan to do:\nMap to 404\nCover it with a test", text, StringComparison.Ordinal);
        Assert.Contains("How to test:\nIt returns 404", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_needs_human_result_carries_the_question_and_no_plan()
    {
        await Triage(new TriageResult(TriageLabel.NeedsHuman, "Which database should it use?", [], RiskLevel.Medium) { Understanding = "A new store is wanted." });
        await Automation().RunAsync(default);

        var text = Assert.Single(_tracker.Actions).Comment!;
        Assert.Contains("Open question:\nWhich database should it use?", text, StringComparison.Ordinal);
        Assert.DoesNotContain("What we plan to do", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "recommended")]
    [InlineData("pl", "zalecane")]
    public async Task A_needs_human_result_with_options_lists_them_numbered_and_marks_the_recommended_one(string? language, string mark)
    {
        _config = _config with { Language = language };
        await Triage(new TriageResult(TriageLabel.NeedsHuman, "Which database should it use?", [], RiskLevel.Medium, ["SQLite", "Postgres\nwith a pool"], 2));
        await Automation().RunAsync(default);

        var text = Assert.Single(_tracker.Actions).Comment!;
        Assert.EndsWith($"\nWhich database should it use?\n1. SQLite\n2. Postgres with a pool ({mark})", text.TrimEnd().ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_verdict_leaves_out_the_other_verdict()
    {
        _config = _config with { OnlyVerdict = "needs-human" };
        await Triage(Ready);
        await Automation().RunAsync(default);

        Assert.Empty(_tracker.Actions);
    }

    [Fact]
    public async Task The_same_result_twice_adds_nothing_and_a_changed_result_adds_one_comment()
    {
        await Triage(Ready);
        await Automation().RunAsync(default);
        await Triage(Ready);
        await Automation().RunAsync(default);
        Assert.Single(_tracker.Actions);

        await Triage(Ready with { Plan = ["Map to 404", "Add a test", "Update the docs"] });
        await Automation().RunAsync(default);

        Assert.Equal(2, _tracker.Actions.Count);
        Assert.Contains("Update the docs", _tracker.Actions[1].Comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_does_not_write_again()
    {
        await Triage(Ready);
        await Automation().RunAsync(default);

        // A new service on the same folders, as after a restart.
        await Automation().RunAsync(default);

        Assert.Single(_tracker.Actions);
    }

    [Fact]
    public async Task A_tracker_error_leaves_triage_done_and_the_write_pending_until_it_goes_through()
    {
        _tracker.Failures = 1;
        await Triage(Ready);
        Assert.NotNull(await new TriageStore(Path.Combine(_temp, "repo"), Path.Combine(_temp, "data")).LoadAsync("1", default));

        var first = await Automation().RunAsync(default);
        Assert.False(first.Succeeded);
        Assert.Empty(_tracker.Actions);

        await Automation().RunAsync(default);
        Assert.Single(_tracker.Actions);
    }

    [Fact]
    public async Task Preview_stores_the_text_on_the_history_and_sends_nothing()
    {
        _config = With(new WriteBackRule(), WriteBackModes.Preview);
        await Triage(Ready);
        await Automation().RunAsync(default);

        Assert.Empty(_tracker.Actions);
        Assert.Contains("How to test:", _tasks.Show(1)!.History.Last(h => h.Kind == "write-back").Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Off_writes_nothing_and_a_tag_only_rule_gets_no_comment()
    {
        _config = With(new WriteBackRule(), WriteBackModes.Off);
        await Triage(Ready);
        await Automation().RunAsync(default);
        Assert.Empty(_tracker.Actions);

        _config = With(new WriteBackRule { Tag = "triaged" });
        await Automation().RunAsync(default);
        Assert.Null(Assert.Single(_tracker.Actions).Comment);
    }

    [Fact]
    public void A_project_is_configured_when_its_settings_have_a_write_back_block_even_in_mode_off()
    {
        Assert.False(new SyncWriteBackConfig().IsConfigured);
        Assert.False(new AutopilotConfig().Sync.WriteBack.IsConfigured);
        Assert.True(ConfigLoader.Parse("""{"sync":{"writeBack":{"mode":"off"}}}""").Sync.WriteBack.IsConfigured);
        Assert.True(ConfigLoader.Parse("""{"sync":{"writeBack":{}}}""").Sync.WriteBack.IsConfigured);
        Assert.False(ConfigLoader.Parse("""{"baseBranch":"main"}""").Sync.WriteBack.IsConfigured);
    }
}
