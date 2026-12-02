namespace Autopilot.Web.Tests;

/// <summary>Tasks 526 and 597 on the Tasks page: Triage again in the bulk bar (queue, progress), and the New task form.</summary>
public sealed class TasksBulkTriageTests
{
    [Fact]
    public void Triage_again_sits_in_the_bulk_bar_between_Add_to_the_pool_and_Close()
    {
        if (TasksHarness.Run("bulk-triage") is not { } r) return;
        Assert.Equal(["Move to group...", "Add to the pool", "Triage again", "Close"], r.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Triage_again_posts_the_tasks_one_at_a_time_shows_n_of_m_and_refreshes_the_list_at_the_end()
    {
        if (TasksHarness.Run("bulk-triage") is not { } r) return;
        Assert.Equal(["3", "4", "1"], r.GetProperty("queued").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, r.GetProperty("maxActive").GetInt32());
        var seen = r.GetProperty("seen").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("Triage again · 0 of 3", seen[0]);
        Assert.Contains("Triage again · 2 of 3", seen[2]);
        Assert.Equal(1, r.GetProperty("listsAfter").GetInt32());
        Assert.True(r.GetProperty("barHidden").GetBoolean());
    }

    [Fact]
    public void A_409_from_a_running_triage_is_waited_out_and_never_shown()
    {
        if (TasksHarness.Run("triage-queue") is not { } r) return;
        Assert.Equal(1, r.GetProperty("refused").GetInt32());
        Assert.Equal(1, r.GetProperty("maxActive").GetInt32());
        Assert.Equal(["3", "4", "1"], r.GetProperty("queued").EnumerateArray().Select(x => x.GetString()));
        Assert.False(r.GetProperty("pageText").GetBoolean());
    }

    [Fact]
    public void Add_task_clears_and_closes_the_form_and_a_second_press_adds_nothing_and_a_not_triaged_row_offers_Run_triage()
    {
        if (TasksHarness.Run("add-task") is not { } r) return;
        Assert.Equal(1, r.GetProperty("posts").GetInt32());
        Assert.False(r.GetProperty("formOpen").GetBoolean());
        Assert.Equal("", r.GetProperty("titleAfter").GetString());
        Assert.Equal(["Run triage"], r.GetProperty("rowsWithRun").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Stale_rows_say_Stale_triage_and_the_filter_is_named_the_same()
    {
        var table = WwwrootFiles.Read("js/tasks-table.js");
        Assert.Contains("'Stale triage'", table);
        Assert.Contains("['stale', 'Stale triage']", WwwrootFiles.Read("js/tasks-filter.js"));
    }
}
