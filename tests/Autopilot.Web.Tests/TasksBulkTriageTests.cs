namespace Autopilot.Web.Tests;

/// <summary>Tasks 526 and 597 on the Tasks page: Triage again in the bulk bar (queue, progress), and the New task form.</summary>
public sealed class TasksBulkTriageTests
{
    [Fact]
    public void Triage_again_sits_in_the_Select_bar_menu_with_no_blue_button_when_a_ticked_row_is_in_the_pool()
    {
        // #860: "3 selected", one blue action only when it fits every row (task 4 is in the pool, so none), ⋯ and a quiet Clear.
        if (TasksHarness.Run("bulk-triage") is not { } r) return;
        Assert.Equal("3 selected", r.GetProperty("say").GetString());
        Assert.Equal(["more", "triage-again", "move", "clear-selection"], r.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(r.GetProperty("blue").EnumerateArray());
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
    public void Stale_rows_keep_their_chip_with_no_button_and_no_words_Stale_triage()
    {
        var table = WwwrootFiles.Read("js/tasks-table.js");
        // Task 646: the words "Stale triage" are gone from the row. #860: the row has no refresh button either; Triage again is
        // in the task's ⋯ and the Select bar.
        Assert.DoesNotContain("Stale triage", table);
        Assert.DoesNotContain("tri-refresh", table);
        Assert.DoesNotContain("onTriage", table);
        Assert.Contains("['stale', 'Triaged under older rules']", WwwrootFiles.Read("js/tasks-filter.js"));
    }
}
