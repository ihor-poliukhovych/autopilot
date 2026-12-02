namespace Autopilot.Web.Tests;

/// <summary>Tasks 526 and 597 on the Tasks page: Triage again in the bulk bar (queue, progress), and the New task form.</summary>
public sealed class TasksBulkTriageTests
{
    [Fact]
    public void Triage_again_sits_in_the_bulk_bar_between_Add_to_the_pool_and_Clear_selection()
    {
        if (TasksHarness.Run("bulk-triage") is not { } r) return;
        Assert.Equal(["Move", "Add to the pool", "Triage again", "Clear selection"], r.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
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
        Assert.Equal(["Not triaged"], r.GetProperty("rowsWithRun").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Stale_rows_get_the_refresh_mark_not_the_words_Stale_triage()
    {
        var table = WwwrootFiles.Read("js/tasks-table.js");
        // Task 646: the words "Stale triage" are gone from the row; an older verdict keeps its chip and gets the refresh mark.
        Assert.DoesNotContain("Stale triage", table);
        Assert.Contains("tri-refresh", table);
        Assert.Contains("['stale', 'Triaged under older rules']", WwwrootFiles.Read("js/tasks-filter.js"));
    }
}
