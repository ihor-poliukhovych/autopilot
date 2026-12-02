using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real js/tasks.js in Node with a fake api (counts every call) and a tiny fake DOM (tests/Autopilot.Web.Tests/js/tasks-harness.mjs).
/// When Node is not installed the checks cannot run and each test returns without asserting.
/// </summary>
public sealed class TasksPageRequestTests
{
    private static JsonElement? Run(string scenario) => TasksHarness.Run(scenario);

    [Fact]
    public void Opening_the_Tasks_page_sends_one_tree_request_and_one_list_request()
    {
        if (Run("visit") is not { } r) return;
        var open = r.GetProperty("afterOpen");
        Assert.Equal(1, open.GetProperty("lists").GetInt32());
        Assert.Equal(1, open.GetProperty("trees").GetInt32());
        var calls = open.GetProperty("calls").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("GET /tasks", calls); // the whole table: every task, no page size
        Assert.Contains("GET /tasks/tree", calls);
    }

    [Fact]
    public void New_task_form_warns_from_the_title_or_description_when_the_named_file_is_not_writable()
    {
        if (Run("new-task-warning") is not { } r) return;
        Assert.Equal(1, r.GetProperty("setupCalls").GetInt32());
        Assert.Equal("", r.GetProperty("empty").GetString());
        Assert.Contains("CONTRIBUTING.md", r.GetProperty("fromBody").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("Not writable:", r.GetProperty("fromBody").GetString(), StringComparison.Ordinal);
        Assert.Equal("", r.GetProperty("inside").GetString());
        Assert.Contains("README.md", r.GetProperty("fromTitle").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_not_triaged_task_shows_a_Run_triage_button_that_starts_triage_and_a_hint_a_triaged_one_shows_neither()
    {
        if (Run("untriaged-next") is not { } r) return;
        var un = r.GetProperty("untriaged");
        Assert.Equal("Run triage", un.GetProperty("text").GetString());
        Assert.Equal("run-triage", un.GetProperty("action").GetString());
        var hint = Assert.Single(un.GetProperty("hint").EnumerateArray()).GetString()!;
        Assert.Contains("Run triage", hint);
        Assert.Contains("pool", hint);
        Assert.Contains(r.GetProperty("posts").EnumerateArray(), p => p.GetString()!.EndsWith("/tasks/2/triage", StringComparison.Ordinal));
        var tr = r.GetProperty("triaged");
        Assert.Equal("Triage again", tr.GetProperty("text").GetString());
        Assert.Equal("triage-task", tr.GetProperty("action").GetString());
        Assert.Equal(0, tr.GetProperty("hint").GetInt32());
    }

    [Fact]
    public void Opening_a_task_by_address_does_not_reload_the_list_or_the_tree()
    {
        if (Run("deeplink") is not { } r) return;
        Assert.Equal(1, r.GetProperty("lists").GetInt32());
        Assert.Equal(1, r.GetProperty("trees").GetInt32());
    }

    [Fact]
    public void Selecting_a_task_loads_its_detail_only_and_Refresh_reloads_the_list_once()
    {
        if (Run("visit") is not { } r) return;
        Assert.Equal(1, r.GetProperty("afterSelect").GetProperty("lists").GetInt32());
        Assert.Equal(1, r.GetProperty("afterSelect").GetProperty("trees").GetInt32());
        Assert.Equal(2, r.GetProperty("afterRefresh").GetProperty("lists").GetInt32());
        Assert.Equal(2, r.GetProperty("afterRefresh").GetProperty("trees").GetInt32());
    }

    [Fact]
    public void An_idle_page_starts_no_timer_and_leaves_nothing_running_after_it_is_closed()
    {
        if (Run("visit") is not { } r) return;
        Assert.Equal(0, r.GetProperty("timers").GetInt32());
    }

    [Fact]
    public void The_poll_runs_only_while_a_run_is_active_and_each_tick_sends_one_list_and_one_tree_request()
    {
        if (Run("poll") is not { } r) return;
        Assert.Equal(1, r.GetProperty("timers").GetInt32());
        Assert.Equal(5000, r.GetProperty("ms").GetInt32());
        Assert.Equal(1, r.GetProperty("before").GetProperty("lists").GetInt32());
        Assert.Equal(2, r.GetProperty("afterTick").GetProperty("lists").GetInt32());
        Assert.Equal(2, r.GetProperty("afterTick").GetProperty("trees").GetInt32());
        Assert.Equal(0, r.GetProperty("liveAfterEnd").GetInt32());
        Assert.Equal(0, r.GetProperty("liveAfterStop").GetInt32());
    }

    [Fact]
    public void An_active_triage_job_starts_the_poll_and_leaving_the_page_stops_it()
    {
        if (Run("triage-poll") is not { } r) return;
        Assert.Equal(1, r.GetProperty("live").GetInt32());
        Assert.Equal(0, r.GetProperty("liveAfterStop").GetInt32());
    }
}
