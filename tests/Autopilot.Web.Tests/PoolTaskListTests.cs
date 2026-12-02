using System.Net;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

public sealed class PoolTaskListTests
{
    private const string TasksUrl = "/api/projects/demo/pool/tasks";
    private static readonly DateTimeOffset T = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, string> NoTitles = [];
    private static readonly Dictionary<string, string?> NoResults = [];

    private static PoolRunEventRecord Merged(string id, int minute, string run = "r1", string? detail = null) =>
        new(run, T.AddMinutes(minute), PoolRunEvent.TaskMerged, id, detail);

    private static PoolQueueTaskView Queued(string id, string readiness = "ready") => new(id, "title " + id, readiness);

    private static IReadOnlyList<PoolTaskEntryView> Build(IEnumerable<PoolRunEventRecord> merges, IEnumerable<PoolSlot>? slots = null, IEnumerable<PoolQueueTaskView>? queue = null) =>
        PoolTaskList.Build(merges, slots ?? [], queue ?? [], NoTitles, NoResults);

    [Fact]
    public void Done_comes_by_merge_time_oldest_first_then_running_then_queue_in_planned_order()
    {
        var list = Build(
            [Merged("3", 5), Merged("1", 1), Merged("2", 3)],
            [new PoolSlot("5", "running", null, T, "implementer", 2), new PoolSlot("4", "running", null, T, "gate", 1)],
            [Queued("9"), Queued("7"), Queued("8")]);

        Assert.Equal(["1", "2", "3", "5", "4", "9", "7", "8"], list.Select(e => e.Id));
        Assert.Equal(["done", "done", "done", "running", "running", "queue", "queue", "queue"], list.Select(e => e.Part));
    }

    [Fact]
    public void Each_part_carries_its_fields()
    {
        var list = PoolTaskList.Build(
            [Merged("1", 1, "run-7", "merged into the pool branch")],
            [new PoolSlot("2", "running", null, T, "reviewer round 2", 3, T.AddMinutes(4))],
            [Queued("3", "needs an answer")],
            new Dictionary<string, string> { ["1"] = "first", ["2"] = "second" },
            new Dictionary<string, string?> { ["1"] = "Published draft PR\nmore text" });

        var done = list[0];
        Assert.Equal(("first", T.AddMinutes(1), "Published draft PR", "run-7"), (done.Title, done.MergedAt, done.Result, done.RunId));
        var running = list[1];
        Assert.Equal(("second", "reviewer round 2", (int?)3, (DateTimeOffset?)T.AddMinutes(4)), (running.Title, running.Stage, running.Attempt, running.Since));
        var queue = list[2];
        Assert.Equal(("title 3", "needs an answer"), (queue.Title, queue.Readiness));
        Assert.Null(queue.MergedAt);
        Assert.Null(done.Readiness);
    }

    [Fact]
    public void A_merged_task_does_not_also_appear_in_queue()
    {
        var list = Build([Merged("1", 1)], queue: [Queued("1"), Queued("2")]);

        Assert.Equal([("done", "1"), ("queue", "2")], list.Select(e => (e.Part, e.Id)));
    }

    [Fact]
    public void A_running_task_does_not_also_appear_in_queue()
    {
        var list = Build([], [new PoolSlot("1", "running", null, T)], [Queued("1"), Queued("2")]);

        Assert.Equal([("running", "1"), ("queue", "2")], list.Select(e => (e.Part, e.Id)));
    }

    [Fact]
    public void A_task_merged_twice_appears_once_at_its_latest_merge()
    {
        var list = Build([Merged("1", 1, "a"), Merged("2", 2, "a"), Merged("1", 3, "b")]);

        Assert.Equal(["2", "1"], list.Select(e => e.Id));
        Assert.Equal("b", list[1].RunId);
    }

    [Fact]
    public void A_merged_task_whose_slot_is_still_there_appears_once_as_done()
    {
        var list = Build([Merged("1", 1)], [new PoolSlot("1", "running", null, T)], [Queued("1")]);

        Assert.Equal([("done", "1")], list.Select(e => (e.Part, e.Id)));
    }

    [Fact]
    public void Waiting_slots_are_not_running()
    {
        var list = Build([], [new PoolSlot("1", "waiting", "touches the same files", T)], [Queued("1")]);

        Assert.Equal([("queue", "1")], list.Select(e => (e.Part, e.Id)));
    }

    [Fact]
    public void The_scope_is_this_run_by_default_and_rejects_unknown_words()
    {
        Assert.Equal("run", PoolTaskList.ParseScope(null));
        Assert.Equal("all", PoolTaskList.ParseScope("All"));
        Assert.Throws<ArgumentException>(() => PoolTaskList.ParseScope("week"));
    }

    [Fact]
    public async Task The_endpoint_lists_done_running_and_queue_once_each_with_counts()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var pool = new PoolService(ui.Workspace, "demo");
        foreach (var id in new[] { "2", "3", "4", "5" })
        {
            pool.Add(id);
        }

        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow); // a live run owns the slots
        state.SetSlot("3", "running", null, DateTimeOffset.UtcNow, "implementer", 1);
        state.SetSlot("4", "waiting", "touches the same files as 3", DateTimeOffset.UtcNow);
        var events = new PoolRunEventStore(ui.Workspace, "demo");
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        events.Append("r1", PoolRunEvent.Start, t);
        events.Append("r1", PoolRunEvent.TaskMerged, t.AddMinutes(2), "1");
        events.Append("r1", PoolRunEvent.TaskMerged, t.AddMinutes(1), "2");

        var (status, body) = await ui.GetAsync(TasksUrl);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("run", body.GetProperty("scope").GetString());
        Assert.Equal("r1", body.GetProperty("runId").GetString());
        var tasks = body.GetProperty("tasks").EnumerateArray().ToList();
        Assert.Equal([("done", "2"), ("done", "1"), ("running", "3"), ("queue", "4"), ("queue", "5")],
            tasks.Select(e => (e.GetProperty("part").GetString()!, e.GetProperty("id").GetString()!)));
        Assert.Equal("implementer", tasks[2].GetProperty("stage").GetString());
        Assert.Equal(1, tasks[2].GetProperty("attempt").GetInt32());
        Assert.Equal("waiting for a slot: touches the same files as 3", tasks[3].GetProperty("readiness").GetString());
        Assert.Equal("r1", tasks[0].GetProperty("runId").GetString());
        Assert.Equal(t.AddMinutes(1), tasks[0].GetProperty("mergedAt").GetDateTimeOffset());
        var counts = body.GetProperty("counts");
        Assert.Equal((2, 1, 2, 2, 5, 2), (counts.GetProperty("done").GetInt32(), counts.GetProperty("running").GetInt32(), counts.GetProperty("queue").GetInt32(),
            counts.GetProperty("thisRunMerged").GetInt32(), counts.GetProperty("thisRunPlanned").GetInt32(), counts.GetProperty("allTimeMerged").GetInt32()));
    }

    [Fact]
    public async Task All_runs_includes_merges_from_an_earlier_run_and_this_run_does_not()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var events = new PoolRunEventStore(ui.Workspace, "demo");
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        events.Append("old", PoolRunEvent.TaskMerged, t, "1");
        events.Append("new", PoolRunEvent.TaskMerged, t.AddMinutes(1), "2");

        var (_, run) = await ui.GetAsync(TasksUrl);
        var (_, explicitRun) = await ui.GetAsync(TasksUrl + "?scope=run");
        var (_, all) = await ui.GetAsync(TasksUrl + "?scope=all");

        static IEnumerable<string> Ids(System.Text.Json.JsonElement body) => body.GetProperty("tasks").EnumerateArray().Select(e => e.GetProperty("id").GetString()!);
        Assert.Equal(["2"], Ids(run));
        Assert.Equal(["2"], Ids(explicitRun));
        Assert.Equal(["1", "2"], Ids(all));
        Assert.Equal("all", all.GetProperty("scope").GetString());
        Assert.Equal("old", all.GetProperty("tasks")[0].GetProperty("runId").GetString());
        Assert.Equal(1, all.GetProperty("counts").GetProperty("thisRunMerged").GetInt32());
        Assert.Equal(2, all.GetProperty("counts").GetProperty("done").GetInt32());
    }

    [Fact]
    public async Task The_all_time_count_leaves_out_merges_made_before_the_last_approved_final_PR()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var events = new PoolRunEventStore(ui.Workspace, "demo");
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        events.Append("a", PoolRunEvent.TaskMerged, t, "1");
        events.Append("a", PoolRunEvent.TaskMerged, t.AddMinutes(1), "2");
        events.Append("a", PoolRunEvent.PersonApproved, t.AddMinutes(2));
        events.Append("b", PoolRunEvent.TaskMerged, t.AddMinutes(3), "3");
        events.Append("c", PoolRunEvent.TaskMerged, t.AddMinutes(4), "4");
        events.Append("c", PoolRunEvent.TaskMerged, t.AddMinutes(5), "4");

        var (_, body) = await ui.GetAsync(TasksUrl + "?scope=all");

        Assert.Equal(2, body.GetProperty("counts").GetProperty("allTimeMerged").GetInt32());
        Assert.Equal(4, body.GetProperty("counts").GetProperty("done").GetInt32());
    }

    [Fact]
    public async Task An_unknown_scope_is_a_bad_request()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.GetAsync(TasksUrl + "?scope=week");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }
}
