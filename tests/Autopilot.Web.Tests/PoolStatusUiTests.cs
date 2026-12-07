namespace Autopilot.Web.Tests;

/// <summary>Reads files of the web project from the repository, found by walking up from the test folder.</summary>
internal static class WwwrootFiles
{
    public static string Read(string relative) => ReadSource(Path.Combine("wwwroot", relative));

    public static string ReadSource(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", relative);
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative + " not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The full path of a file under wwwroot, for tools that need a path.</summary>
    public static string FullPath(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}

/// <summary>What the Pool page is made of: the source of the page, checked for the parts the design asks for.</summary>
public sealed class PoolStatusUiTests
{
    private static string Wwwroot(string relative) => WwwrootFiles.Read(relative);

    // Owner, 30 Nov: the five-step stepper (Planned, Running, Waiting for you, Final PR, Done) is gone; the progress
    // starts with the percent done and the time left.
    [Fact]
    public void The_progress_has_no_five_step_stepper_and_leads_with_percent_and_time_left()
    {
        var js = Wwwroot("js/poolstatus.js");
        Assert.DoesNotContain("export const STEPS", js);
        Assert.DoesNotContain("export function stepper(", js);
        var pool = Wwwroot("js/pool.js");
        Assert.DoesNotContain("pool-steps", pool);
        Assert.DoesNotContain("pool-eta", pool);
        Assert.Contains("est.main", pool);
        Assert.DoesNotContain(".pool-step", Wwwroot("app.css"));
    }

    [Fact]
    public void Strip_queue_and_events_use_the_status_fields()
    {
        var status = Wwwroot("js/poolstatus.js");
        var js = Wwwroot("js/pool.js");
        Assert.Contains("status?.progress?.done", status);
        Assert.Contains("status?.queue", status);
        Assert.Contains("status?.timeline", status);
        Assert.Contains("status?.agentRunsToday", status);
        Assert.Contains("entry?.taskId", status);
        Assert.Contains("queueRowView(row, slot, waitOf(status, row.id))", js);
        Assert.Contains("queueWindow(rows, showAllRows)", js);
        Assert.Contains("eventWindow(timeline, showAllEvents)", js); // the timeline, narrowed to TaskSignal from the signals line (#858)
        Assert.Contains("/pool/status", js);
        Assert.Contains("Nothing has run yet", js);
    }

    [Fact]
    public void Status_is_read_again_by_the_existing_poll_and_an_open_menu_is_not_redrawn()
    {
        var js = Wwwroot("js/pool.js");
        // #574: the live indicator reads again every 10 s (D-047), like the other self-refreshing pages.
        Assert.Contains("EVERY_S = 10", js);
        Assert.Contains("liveIndicator({ every: EVERY_S", js);
        var refresh = js[js.IndexOf("async function refresh", StringComparison.Ordinal)..];
        refresh = refresh[..refresh.IndexOf("// ----- the run confirmation", StringComparison.Ordinal)];
        Assert.Contains("/pool/status", refresh);
        Assert.DoesNotContain("menuOpen", refresh); // #648: no menus, nothing to keep open
    }

    [Fact]
    public void Queue_rows_are_34px_drag_rows_with_a_keyboard_way_and_one_quiet_menu()
    {
        var js = Wwwroot("js/pool.js");
        var css = Wwwroot("app.css");
        // #648: no ⋮ menu with Move up/down; #858: one quiet ⋯ per row (Move to the top, Open in Pipeline, Remove from the pool).
        foreach (var gone in new[] { "kebab(", "'Move to top'", "'Move up'", "'Move down'", "pool-menu'" })
        {
            Assert.DoesNotContain(gone, js);
        }

        Assert.Contains("/pool/${encodeURIComponent(id)}/move", js);
        Assert.Contains("attachDrag(list", js);
        Assert.Contains("keyTarget(ev.key", js);
        Assert.Contains("'aria-keyshortcuts': 'Alt+ArrowUp Alt+ArrowDown Alt+Home'", js);
        Assert.Matches(@"\.pool-q\s*\{[^}]*height: 34px", css);
        Assert.Matches(@"\.pool-slot\s*\{[^}]*height: 34px", css);
        Assert.DoesNotContain("pool-kebab", css);
    }
    [Fact]
    public void Run_dialog_uses_the_existing_start_request_with_a_trapped_focus()
    {
        var js = Wwwroot("js/pool.js");
        Assert.Contains("'Confirm and run'", js);
        Assert.Contains("/pool/run", js);
        Assert.Contains("Nothing starts until you confirm.", js);
        var dom = Wwwroot("js/dom.js");
        Assert.Contains("trapTab(dialog, ev)", dom);
        Assert.Contains("dialog.showModal()", dom);
        Assert.Contains("'cancel'", dom);
    }

    [Fact]
    public void Settings_open_in_a_modal_dialog_from_Settings_in_effect_and_the_columns_follow_the_board()
    {
        var js = Wwwroot("js/pool.js");
        var unattended = Wwwroot("js/poolunattended.js");
        // #574: running now and the queue on the left, events and the settings in effect on the right. #618: Change opens
        // the settings (the same panel as before) in a modal dialog instead of inside the Settings in effect panel.
        Assert.Contains("h('div', { class: 'pool-col' }, slotsPanel, queue)", js);
        Assert.Contains("h('div', { class: 'pool-col' }, events, facts)", js);
        Assert.Contains("'data-part': 'pool-change', 'aria-haspopup': 'dialog', onclick: openEditor", js);
        Assert.DoesNotContain("'aria-controls': 'pool-editor'", js);
        Assert.DoesNotContain("put(editor, extra.element)", js);
        Assert.Contains("openSettingsDialog({", js);
        Assert.Contains("h('details', { class: 'card pool-panel', open: true", unattended);
        Assert.Contains("return { element: holder, collect:", unattended);
        Assert.Contains("extra.element", js);
    }

    [Fact]
    public void The_parked_answered_and_master_decision_tables_are_gone_and_no_text_names_them()
    {
        // #613: the Pool page has no tables under its columns. Their actions are in the Inbox and on the Needs you page.
        var files = new[] { "js/pool.js", "js/poolunattended.js", "js/settingsautopilot.js" }.ToDictionary(f => f, Wwwroot);
        foreach (var (file, js) in files)
        {
            foreach (var old in new[] { "Parked for you", "Answered in Autopilot mode", "Decisions of the pool master", "parkedCard", "selfAnsweredCard", "decisionsCard", "extraRight", "refreshLive", "data-part': 'self-answered'" })
            {
                Assert.False(js.Contains(old, StringComparison.Ordinal), $"{file} still names '{old}'");
            }
        }

        // The Autopilot mode confirmation points to where the answers (and Undo) now are.
        Assert.Contains("listed in the Inbox under \"Answered by the master\" with an Undo button", files["js/settingsautopilot.js"], StringComparison.Ordinal);
    }

    [Fact]
    public void Phone_and_tablet_stack_the_columns_and_wrap_the_tiles()
    {
        var css = Wwwroot("app.css");
        var phone = css[css.IndexOf("/* Pool page on a tablet and a phone", StringComparison.Ordinal)..];
        Assert.Contains("@media (max-width: 1180px) { .pool-cols { grid-template-columns: minmax(0, 1fr); } }", phone);
        Assert.Contains(".pool-dash .tiles { grid-template-columns: repeat(2, minmax(0, 1fr)); }", phone);
        Assert.Contains(".pool-slot .k, .pool-subs .lab { display: none; }", phone);
    }

    [Fact]
    public void Integration_block_shows_five_newest_collapsed_and_all_when_toggled()
    {
        var js = Wwwroot("js/poolintegration.js");
        Assert.Contains("COLLAPSED_COUNT = 5", js);
        Assert.Contains("sorted.slice(0, COLLAPSED_COUNT)", js);
        Assert.Contains("new Date(b.mergedAt) - new Date(a.mergedAt)", js);
        Assert.Contains("sorted.length > COLLAPSED_COUNT", js);
        Assert.Contains("`Show all ${sorted.length}`", js);
        Assert.Contains("'Show fewer'", js);
        Assert.Contains("tasks'} merged", js);
        Assert.Contains("#${m.workItemId} (${m.taskBranch})", js);
        Assert.Contains("mergesList(merges)", js);
        var css = Wwwroot("app.css");
        var block = css[css.IndexOf("/* Integration branch block", StringComparison.Ordinal)..css.IndexOf("/* Pool page on a tablet and a phone", StringComparison.Ordinal)];
        Assert.DoesNotContain("max-height", block);
        Assert.DoesNotContain("overflow", block);
    }

    [Fact]
    public void Integration_branch_card_is_gone_and_the_final_pr_and_merged_tasks_are_in_the_header()
    {
        var unattended = Wwwroot("js/poolunattended.js");
        Assert.DoesNotContain("finalPrCard", unattended);
        Assert.DoesNotContain("data-part': 'final-pr'", unattended);
        Assert.DoesNotContain("mergesList", unattended);
        var pool = Wwwroot("js/pool.js");
        Assert.Contains("finalPrControl(key, i)", pool);
        Assert.Contains("openFinalPr(key, status.integration,", pool);
        Assert.Contains("mergedTasks(i)", pool);
        Assert.Contains("h('code', { class: 'pool-branch' }, branch)", pool);
        var js = Wwwroot("js/poolintegration.js");
        // #858: the meta line shows only the link to an open PR; opening the draft is the state line's step or a ⋯ item.
        Assert.Contains("if (!i || !i.enabled || !i.branch || !i.finalPrUrl) return null;", js);
        Assert.Contains("'Final PR (draft) ↗'", js);
        Assert.Contains("export async function openFinalPr(", js);
        Assert.DoesNotContain("'Open the final PR (draft)…'", js);
        Assert.Contains("/pool/integration/pr", js);
        Assert.Contains("'data-part': 'pool-merged'", js);
    }

    [Fact]
    public void The_task_branch_is_in_the_detail_panel_on_every_tab()
    {
        var js = Wwwroot("js/pipeline.js");
        Assert.Contains("item.lastRun && item.lastRun.branch", js);
        Assert.Contains("'data-row': 'task-branch'", js);
        // The meta line sits above the tab body, so the Task and the Pipeline tab both show it.
        Assert.True(js.IndexOf("meta.length ? h('div', { class: 'meta pdetail-meta' }, meta)", StringComparison.Ordinal)
            < js.IndexOf("body || h('div', { class: 'pdetail-pipeline' }", StringComparison.Ordinal));
    }

    [Fact]
    public void Integration_block_groups_the_expanded_list_by_day()
    {
        var js = Wwwroot("js/poolintegration.js");
        Assert.Contains("'Today'", js);
        Assert.Contains("'Yesterday'", js);
        Assert.Contains("toLocaleDateString", js);
        Assert.Contains("groupByDay(sorted)", js);
        Assert.Contains("getFullYear(), d.getMonth(), d.getDate()", js);
    }

    [Fact]
    public void Integration_block_remembers_the_choice_and_defaults_to_collapsed()
    {
        var js = Wwwroot("js/poolintegration.js");
        Assert.Contains("localStorage.getItem(EXPANDED_KEY) === 'true'", js);
        Assert.Contains("localStorage.setItem(EXPANDED_KEY", js);
        Assert.Contains("catch { return false; }", js);
    }

    [Fact]
    public void A_unit_is_a_suffix_inside_the_number_field_wrapper()
    {
        var js = Wwwroot("js/poolunattended.js");
        Assert.Contains("h('span', { class: 'pool-numbox' }, input, unit ? h('span', { class: 'pool-unit'", js);
        // #618: a number field keeps its text in the dialog's draft; Save checks it (the unit is still the '%' suffix).
        Assert.Contains("number('set-stop-at', 'stopAtUsagePercent', 1, 100, '80', '%')", js);
        Assert.DoesNotContain("pool-with-unit", js);
    }

    [Fact]
    public void Number_fields_share_one_box_and_the_unit_is_right_aligned()
    {
        var css = Wwwroot("app.css");
        Assert.Contains(".pool-numbox { display: inline-flex; align-items: center; box-sizing: border-box; width: 6rem; height: var(--h-control);", css);
        Assert.Contains("text-align: right", css[css.IndexOf(".pool-numbox input.pool-num", StringComparison.Ordinal)..]);
        Assert.Contains(".pool-unit {", css);
        Assert.Contains(".pool-set { display: flex; align-items: center; justify-content: space-between; gap: var(--s3); min-height: 48px;", css);
    }

    [Fact]
    public void The_schedule_form_is_a_two_column_grid_that_becomes_one_column_on_a_phone()
    {
        var css = Wwwroot("app.css");
        Assert.Contains(".pool-sched-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr));", css);
        var phone = css[css.IndexOf("@media (max-width: 640px)", css.IndexOf(".pool-sched-grid", StringComparison.Ordinal), StringComparison.Ordinal)..];
        Assert.Contains(".pool-sched-grid { grid-template-columns: minmax(0, 1fr); }", phone);
        Assert.Contains(".pool-sched .field select { box-sizing: border-box; width: 100%; height: var(--h-control);", css.Replace(".pool-sched .field input:not([type=\"checkbox\"]), ", ""));
    }

    [Fact]
    public void The_schedule_form_has_one_help_line_a_primary_and_a_secondary_button_and_marks_optional_once()
    {
        var js = Wwwroot("js/poolunattended.js");
        Assert.DoesNotContain("Nothing is scheduled.", js);
        Assert.Contains("'Review and schedule')", js);
        Assert.Contains("class: 'primary'", js);
        Assert.Contains("class: 'secondary', onclick: () => closeForm() }, 'Cancel')", js);
        Assert.Contains("'Stop starting tasks at (optional)'", js);
        Assert.Contains("'Most tasks (optional)'", js);
        Assert.DoesNotContain("'Optional.'", js);
        Assert.Equal(1, js.Split("It runs on this computer, as your user. Results are drafts").Length - 1);
    }

    [Fact]
    public void The_schedule_row_says_Not_scheduled_when_unset_and_the_plan_when_set()
    {
        var js = Wwwroot("js/poolunattended.js");
        Assert.Contains("export function scheduleSummaryText(schedule)", js);
        Assert.Contains("if (!schedule.set) return 'Not scheduled';", js);
        // 'every day 02:00' with an until of 06:00 reads 'Every day 02:00, stops starting at 06:00'.
        Assert.Contains("when.charAt(0).toUpperCase()}${when.slice(1)}${p.until ? `, stops starting at ${p.until}` : ''}", js);
        Assert.Contains("scheduleSummaryText(schedule)", js);
    }

    [Fact]
    public void An_override_marker_is_drawn_only_where_the_api_sends_the_project_default()
    {
        var unattended = Wwwroot("js/poolunattended.js");
        Assert.Contains("overrides(s)", unattended);
        Assert.Contains("Project default:", unattended);
        // The backend stores no project default for a pool setting, so it sends no `defaults` and nothing is marked.
        Assert.DoesNotContain("Defaults", WwwrootFiles.ReadSource("Operations.cs"));
    }
}
