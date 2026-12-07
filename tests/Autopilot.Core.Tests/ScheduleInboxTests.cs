using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 585, slice 5: a failed or stopped run is one Inbox item per schedule; the next done run closes it.</summary>
public sealed class ScheduleInboxTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PromptScheduleStore NewStore()
    {
        var store = new PromptScheduleStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        store.Add(new PromptSchedule("hello", "Hello", "Say hello.", "daily", "23:59"));
        return store;
    }

    private static void Run(PromptScheduleStore store, string state, string summary)
    {
        var run = store.TryStartRun("hello", true, TimeSpan.FromHours(1))!;
        store.FinishRun(run.Id, state, summary, 0.1m);
    }

    [Fact]
    public void A_failed_run_adds_one_item_named_after_the_schedule()
    {
        var store = NewStore();
        Run(store, PromptRunStates.Failed, "The tool crashed.\nmore");

        var item = Assert.Single(ScheduleInbox.Entries(store));
        Assert.Equal("hello", item.ScheduleId);
        Assert.Equal("Schedule Hello stopped: The tool crashed.", item.Title);
    }

    [Fact]
    public void A_second_failed_run_does_not_add_another_item()
    {
        var store = NewStore();
        Run(store, PromptRunStates.Failed, "First failure.");
        Run(store, PromptRunStates.Stopped, "Second failure.");

        var item = Assert.Single(ScheduleInbox.Entries(store));
        Assert.Contains("Second failure.", item.Title);
    }

    [Fact]
    public void A_done_run_closes_the_item()
    {
        var store = NewStore();
        Run(store, PromptRunStates.Failed, "Broken.");
        Assert.Single(ScheduleInbox.Entries(store));

        Run(store, PromptRunStates.Done, "All fine.");

        Assert.Empty(ScheduleInbox.Entries(store));
    }

    [Fact]
    public void A_done_report_that_only_mentions_stopped_gives_no_item()
    {
        var store = NewStore();
        Run(store, PromptRunStates.Done, "I found three problems ... the implementer was stopped at 60 minutes");

        Assert.False(store.Runs("hello")[0].NeedsLook);
        Assert.Empty(ScheduleInbox.Entries(store));
    }

    [Fact]
    public void A_done_run_that_starts_with_blocked_gives_an_item_titled_with_that_line()
    {
        var store = NewStore();
        Run(store, PromptRunStates.Done, "blocked: cannot read the run folder\nmore");

        Assert.True(store.Runs("hello")[0].NeedsLook);
        Assert.Equal("Schedule Hello stopped: blocked: cannot read the run folder", Assert.Single(ScheduleInbox.Entries(store)).Title);
    }

    [Fact]
    public void A_running_run_keeps_the_item_until_it_finishes()
    {
        var store = NewStore();
        Run(store, PromptRunStates.Failed, "Broken.");
        store.TryStartRun("hello", false, TimeSpan.FromHours(1));

        Assert.Single(ScheduleInbox.Entries(store));
    }
}
