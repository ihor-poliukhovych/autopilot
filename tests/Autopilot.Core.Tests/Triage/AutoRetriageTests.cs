using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;
using Autopilot.Core.Triage;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Triage;

/// <summary>Task 842: stale needs-human questions are triaged again, once, when the triage prompt version changes.</summary>
public sealed class AutoRetriageTests : IDisposable
{
    private static readonly TriageResult Question = new(TriageLabel.NeedsHuman, "Which order?", [], RiskLevel.Low, ["by name", "by date"], 0);
    private static readonly TriageResult Ready = new(TriageLabel.AgentReady, "Clear.", ["Sorted."], RiskLevel.Low);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class Items(params WorkItem[] items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Saves a triage made under an older prompt version, so it counts as stale.</summary>
    private static async Task SaveOldAsync(TriageStore store, WorkItem item, TriageResult result)
    {
        await store.SaveAsync(item, result, CancellationToken.None);
        var record = (await store.LoadRecordAsync(item.Id, CancellationToken.None))! with { PromptVersion = "old-version" };
        await File.WriteAllTextAsync(store.JsonPath(item.Id), JsonSerializer.Serialize(record, ConfigLoader.JsonOptions));
    }

    private static WorkItem Item(int n) => new(n.ToString(System.Globalization.CultureInfo.InvariantCulture), "Task " + n, "Text " + n, []);

    private (TriageStore Store, WorkItem[] Items) Setup(params (int N, TriageResult Result, bool Old)[] triages)
    {
        var store = new TriageStore(_temp);
        var items = triages.Select(t => Item(t.N)).ToArray();
        foreach (var (n, result, old) in triages)
        {
            if (old)
            {
                SaveOldAsync(store, Item(n), result).GetAwaiter().GetResult();
            }
            else
            {
                store.SaveAsync(Item(n), result, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        return (store, items);
    }

    private static async Task<IReadOnlyList<WorkItemListEntry>> ListAsync(TriageStore store, WorkItem[] items) =>
        await new WorkItemListService(new Items(items), store).ListAsync(CancellationToken.None);

    /// <summary>Re-triages like the pipeline: the new triage is saved for the text and the current version.</summary>
    private static Func<string, CancellationToken, Task<bool>> Saving(TriageStore store, WorkItem[] items, List<string> calls, TriageResult result) => async (id, ct) =>
    {
        calls.Add(id);
        await store.SaveAsync(items.Single(i => i.Id == id), result, ct);
        return true;
    };

    [Fact]
    public async Task Three_stale_questions_are_triaged_one_by_one_and_none_is_stale_afterwards()
    {
        var (store, items) = Setup((1, Question, true), (2, Question, true), (3, Question, true));
        var ids = StaleTriageRetrier.StaleQuestionIds(await ListAsync(store, items));
        var calls = new List<string>();
        var running = 0;
        var overlap = false;
        var save = Saving(store, items, calls, Question);

        var result = await StaleTriageRetrier.RunAsync(ids, 20, new CountingAgentRunBudget(100), async (id, ct) =>
        {
            overlap |= Interlocked.Increment(ref running) > 1;
            var ok = await save(id, ct);
            Interlocked.Decrement(ref running);
            return ok;
        }, CancellationToken.None);

        Assert.Equal(["1", "2", "3"], calls);
        Assert.False(overlap);
        Assert.Equal(new StaleRetriageResult(3, 0, 0, null), result);
        Assert.All(await ListAsync(store, items), e => Assert.False(e.Triage!.Stale));
    }

    [Fact]
    public async Task With_a_cap_of_two_the_third_question_stays_stale()
    {
        var (store, items) = Setup((1, Question, true), (2, Question, true), (3, Question, true));
        var ids = StaleTriageRetrier.StaleQuestionIds(await ListAsync(store, items));
        var calls = new List<string>();

        var result = await StaleTriageRetrier.RunAsync(ids, 2, new CountingAgentRunBudget(100), Saving(store, items, calls, Question), CancellationToken.None);

        Assert.Equal(["1", "2"], calls);
        Assert.Equal(1, result.Left);
        var left = Assert.Single(await ListAsync(store, items), e => e.Triage!.Stale);
        Assert.Equal("3", left.Id);
        Assert.True(left.Triage!.RulesChanged);
    }

    [Fact]
    public async Task The_daily_agent_run_limit_stops_the_job_and_no_further_call_is_made()
    {
        var (store, items) = Setup((1, Question, true), (2, Question, true), (3, Question, true));
        var ids = StaleTriageRetrier.StaleQuestionIds(await ListAsync(store, items));
        var calls = new List<string>();

        var result = await StaleTriageRetrier.RunAsync(ids, 20, new CountingAgentRunBudget(1), Saving(store, items, calls, Question), CancellationToken.None);

        Assert.Equal(["1"], calls);
        Assert.Equal(1, result.Retriaged);
        Assert.Equal(2, result.Left);
        Assert.NotNull(result.StoppedBecause);
    }

    [Fact]
    public async Task A_failed_triage_is_counted_and_the_next_item_is_still_tried()
    {
        var calls = new List<string>();

        var result = await StaleTriageRetrier.RunAsync(["1", "2"], 20, new CountingAgentRunBudget(10), (id, _) =>
        {
            calls.Add(id);
            return Task.FromResult(id == "2");
        }, CancellationToken.None);

        Assert.Equal(["1", "2"], calls);
        Assert.Equal(new StaleRetriageResult(1, 1, 0, null), result);
    }

    [Fact]
    public async Task An_item_stopped_by_the_usage_limit_is_parked_triaged_again_and_not_counted_as_failed()
    {
        const string Limit = "You've hit your 5-hour limit · resets 10pm";
        var calls = new List<string>();
        var parked = new List<string>();
        var waits = new List<TimeSpan>();

        var result = await StaleTriageRetrier.RunAsync(["1", "2"], 20, new CountingAgentRunBudget(10),
            (id, _) =>
            {
                calls.Add(id);
                return Task.FromResult<IReadOnlyList<string>>(id == "1" && calls.Count == 1 ? [Limit] : []);
            },
            (id, text) => parked.Add($"{id}: {text}"),
            wait => { waits.Add(wait); return Task.CompletedTask; },
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse("2026-12-13T19:00:00Z")), TimeZoneInfo.Utc, CancellationToken.None);

        Assert.Equal(["1", "1", "2"], calls);
        Assert.Equal(["1: Paused: usage limit, resumes at 22:00"], parked);
        Assert.Equal([TimeSpan.FromHours(3) + Autopilot.Core.Jobs.UsageLimitParking.ResetMargin], waits);
        Assert.Equal(new StaleRetriageResult(2, 0, 0, null), result);
    }

    [Fact]
    public async Task An_item_that_stays_at_the_limit_ends_failed_after_three_tries()
    {
        const string Limit = "You've hit your 5-hour limit · resets 10pm";
        var calls = 0;

        var result = await StaleTriageRetrier.RunAsync(["1"], 20, new CountingAgentRunBudget(10),
            (_, _) => { calls++; return Task.FromResult<IReadOnlyList<string>>([Limit]); },
            (_, _) => { }, _ => Task.CompletedTask,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse("2026-12-13T19:00:00Z")), TimeZoneInfo.Utc, CancellationToken.None);

        Assert.Equal(Autopilot.Core.Jobs.UsageLimitParking.MaxAttempts, calls);
        Assert.Equal(1, result.Failed);
    }

    [Fact]
    public async Task Agent_ready_fresh_and_text_changed_items_are_not_picked()
    {
        var (store, items) = Setup((1, Ready, true), (2, Question, false), (3, Question, true), (4, Question, false));
        // Item 4 keeps its fresh triage but its text changed afterwards: stale for another reason than the rules.
        items[3] = items[3] with { Body = "Edited text" };

        var entries = await ListAsync(store, items);

        Assert.True(entries.Single(e => e.Id == "4").Triage!.Stale);
        Assert.Equal(["3"], StaleTriageRetrier.StaleQuestionIds(entries));
    }

    private AutoRetriageTrigger Trigger(string version, string project = "demo") =>
        new(new WorkspaceSettings(new Ws(Path.Combine(_temp, "ws"))), project, version);

    private static Func<CancellationToken, Task<IReadOnlyList<WorkItemListEntry>>> Stale(int count) => _ =>
        Task.FromResult<IReadOnlyList<WorkItemListEntry>>([.. Enumerable.Range(1, count).Select(n =>
            new WorkItemListEntry(n.ToString(System.Globalization.CultureInfo.InvariantCulture), "T", null, null, null,
                new TriageSummary("needs-human", "low", "r", DateTimeOffset.UtcNow, true, RulesChanged: true), null, false, null))]);

    [Fact]
    public async Task A_new_version_queues_once_and_a_second_look_does_nothing()
    {
        var config = new TriageConfig();

        Assert.True(await Trigger("v1").TakeAsync(config, Stale(2), CancellationToken.None));
        Assert.False(await Trigger("v1").TakeAsync(config, Stale(2), CancellationToken.None));
        Assert.True(await Trigger("v2").TakeAsync(config, Stale(2), CancellationToken.None));
    }

    [Fact]
    public async Task The_version_is_kept_per_project()
    {
        Assert.True(await Trigger("v1", "one").TakeAsync(new TriageConfig(), Stale(1), CancellationToken.None));
        Assert.True(await Trigger("v1", "two").TakeAsync(new TriageConfig(), Stale(1), CancellationToken.None));
    }

    [Fact]
    public async Task With_the_setting_off_nothing_runs_and_the_version_still_counts_as_seen()
    {
        Assert.False(await Trigger("v1").TakeAsync(new TriageConfig { AutoRetriageOnRulesChange = false }, Stale(2), CancellationToken.None));
        // Turning the setting on later does not start a run for a version that was already seen.
        Assert.False(await Trigger("v1").TakeAsync(new TriageConfig(), Stale(2), CancellationToken.None));
    }

    [Fact]
    public async Task A_cap_of_zero_or_no_stale_question_queues_nothing()
    {
        Assert.False(await Trigger("v1").TakeAsync(new TriageConfig { AutoRetriageMax = 0 }, Stale(2), CancellationToken.None));
        Assert.False(await Trigger("v2").TakeAsync(new TriageConfig(), Stale(0), CancellationToken.None));
    }

    [Fact]
    public void The_settings_default_on_with_a_cap_of_twenty_and_a_negative_cap_is_a_problem()
    {
        var config = ConfigLoader.Parse("""{ "pool": { "unattended": true } }""");
        Assert.True(config.Triage.AutoRetriageOnRulesChange);
        Assert.Equal(20, config.Triage.AutoRetriageMax);

        var set = ConfigLoader.Parse("""{ "triage": { "autoRetriageOnRulesChange": false, "autoRetriageMax": 5 } }""");
        Assert.False(set.Triage.AutoRetriageOnRulesChange);
        Assert.Equal(5, set.Triage.AutoRetriageMax);
        Assert.Contains(ConfigLoader.Validate(set with { Triage = set.Triage with { AutoRetriageMax = -1 } }), p => p.Contains("triage.autoRetriageMax", StringComparison.Ordinal));
        Assert.DoesNotContain(ConfigLoader.Validate(set), p => p.Contains("triage.autoRetriageMax", StringComparison.Ordinal));
    }
}
