using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #860, the button rules of the Tasks page (docs/design/button-design/page-tasks.html): no button in a task row, a quiet
/// Select and View ▾ with an outlined "+ New task" (blue only for an empty list), "In the pool" as a real filter tab, and the
/// group panel and the Select bar with at most one blue button. The scenarios run the real tasks.js in Node (TasksHarness);
/// without Node they return without asserting.
/// </summary>
public sealed class TasksButtonRulesTests
{
    private static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];

    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(
        "const m = await import('./tasks-actions.js');\n" + body);

    [Fact]
    public void The_head_has_quiet_Select_and_View_an_outlined_New_task_and_no_button_in_any_row()
    {
        if (TasksHarness.Run("head-buttons") is not { } r) return;
        Assert.Contains("bt g", r.GetProperty("select").GetString());
        Assert.Contains("tb-quiet", r.GetProperty("select").GetString());
        Assert.Contains("bt g", r.GetProperty("view").GetString());
        Assert.Contains("tb-quiet", r.GetProperty("view").GetString());
        var newTask = r.GetProperty("newTask").GetString()!;
        Assert.StartsWith("bt ", newTask);
        Assert.DoesNotContain("bt p", newTask);
        Assert.Empty(r.GetProperty("blue").EnumerateArray());
        Assert.Equal(["Flat list", "Labels column", "Group automatically", "Undo last grouping"], Strings(r.GetProperty("viewItems")).Select(x => x.Replace("✓", "")));
        Assert.Equal(0, r.GetProperty("rowMenus").GetInt32());
        Assert.Equal(0, r.GetProperty("oldBoxes").GetInt32());
    }

    [Fact]
    public void In_the_pool_is_a_tab_of_the_triage_filter_and_keeps_only_the_tasks_in_the_pool()
    {
        if (TasksHarness.Run("head-buttons") is not { } r) return;
        var tabs = Strings(r.GetProperty("tabs"));
        Assert.Equal("In the pool1", tabs[^1]);
        Assert.Equal(["4"], Strings(r.GetProperty("inPool")));
        Assert.Equal("true", r.GetProperty("poolOn").GetString());
        Assert.True(r.GetProperty("clearShown").GetBoolean());
        Assert.Equal(["10", "1", "2", "3", "4"], Strings(r.GetProperty("allAgain")));
    }

    [Fact]
    public void New_task_is_blue_only_while_the_list_is_empty()
    {
        if (TasksHarness.Run("head-empty") is not { } r) return;
        Assert.Contains("bt p", r.GetProperty("newTask").GetString());
        Assert.Single(r.GetProperty("blue").EnumerateArray());
    }

    [Fact]
    public void The_group_panel_has_one_blue_next_step_and_the_rest_in_the_menu_with_Close_group_last_in_red()
    {
        if (TasksHarness.Run("group-panel") is not { } r) return;
        Assert.Equal(["Add 1 ready to the pool"], Strings(r.GetProperty("blue")));
        Assert.Equal(["new-task", "new-subgroup", "run-pool-group", "close-group"], Strings(r.GetProperty("items")));
        Assert.Equal(["close-group"], Strings(r.GetProperty("red")));
        Assert.Equal("1 open task is ready and not in the pool", r.GetProperty("line").GetString());
        Assert.Equal(["2"], Strings(r.GetProperty("posted")));
    }

    [Fact]
    public void The_group_model_offers_add_ready_then_the_final_PR_then_nothing()
    {
        var r = Run("""
            const kid = (id, closed = false) => ({ id, counts: null, closed, children: [] });
            const g = (counts, closed = false) => ({ id: 10, counts, closed, children: [kid(1), kid(2), { id: 20, counts: { done: 0, inProgress: 1, needsYou: 0, notStarted: 0 }, children: [kid(3)] }, kid(4, true)] });
            const items = [
              { id: '1', triage: { label: 'agent-ready' }, inPool: false },
              { id: '2', triage: { label: 'needs-human' }, inPool: false },
              { id: '3', triage: { label: 'agent-ready' }, inPool: false },
              { id: '4', triage: { label: 'agent-ready' }, inPool: false, closed: true } ];
            const open = { done: 1, inProgress: 2, needsYou: 1, notStarted: 0 };
            const done = { done: 4, inProgress: 0, needsYou: 0, notStarted: 0 };
            const ready = m.groupModel(g(open), items);
            const fin = m.groupModel(g(done), []);
            const noInt = m.groupModel(g(done), [], { integration: false });
            const idle = m.groupModel(g(open), items.map(i => ({ ...i, inPool: true })), { canMove: false });
            const shut = m.groupModel(g(open, true), items);
            const p = x => x.primary && x.primary.label;
            const acts = x => x.menu.map(i => i.action);
            console.log(JSON.stringify({ ready: [p(ready), ready.ready], fin: p(fin), noInt: p(noInt), idle: [p(idle), idle.line, acts(idle)], shut: [p(shut), acts(shut)], menu: acts(ready) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Add 2 ready to the pool", v.GetProperty("ready")[0].GetString());
        Assert.Equal(["1", "3"], Strings(v.GetProperty("ready")[1]));
        Assert.Equal("Open the final PR", v.GetProperty("fin").GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("noInt").ValueKind);
        Assert.Equal(JsonValueKind.Null, v.GetProperty("idle")[0].ValueKind);
        Assert.StartsWith("Nothing waits on you", v.GetProperty("idle")[1].GetString());
        Assert.Equal(["new-task", "new-subgroup", "run-pool-group", "close-group"], Strings(v.GetProperty("idle")[2]));
        Assert.Equal(JsonValueKind.Null, v.GetProperty("shut")[0].ValueKind);
        Assert.Equal(["new-task", "new-subgroup", "move-group", "reopen-group"], Strings(v.GetProperty("shut")[1]));
        Assert.Equal(["new-task", "new-subgroup", "run-pool-group", "move-group", "close-group"], Strings(v.GetProperty("menu")));
    }

    [Fact]
    public void A_tracker_group_offers_no_write_action_only_the_run_of_its_open_tasks()
    {
        var r = Run("""
            const g = { id: 10, counts: { done: 0, inProgress: 0, needsYou: 0, notStarted: 1 }, closed: false, readOnly: true, children: [{ id: 1, counts: null, closed: false, children: [] }] };
            const items = [{ id: '1', triage: { label: 'agent-ready' }, inPool: false }];
            const x = m.groupModel(g, items, { readOnly: true });
            const y = m.groupModel({ ...g, closed: true }, items, { readOnly: true });
            console.log(JSON.stringify({ menu: x.menu.map(i => i.action), primary: x.primary && x.primary.action, closed: y.menu.map(i => i.action) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["run-pool-group"], Strings(v.GetProperty("menu")));
        Assert.Equal("add-ready", v.GetProperty("primary").GetString());
        Assert.Empty(Strings(v.GetProperty("closed")));
    }

    [Fact]
    public void The_Select_bar_is_blue_only_when_Add_to_the_pool_fits_every_row_and_Triage_again_is_always_in_the_menu()
    {
        var r = Run("""
            const out = { id: '1', inPool: false }, pooled = { id: '2', inPool: true }, shut = { id: '3', closed: true };
            const v = (list, o) => { const x = m.selectModel(list, o); return [x.say, x.primary ? x.primary.label : null, x.menu.map(i => i.action)]; };
            console.log(JSON.stringify({ fits: v([out, { ...out, id: '5' }]), mixed: v([out, pooled]), allIn: v([pooled], { groups: false }), closed: v([out, shut]), unknown: v([out, null]) }));
            """);
        if (r is not { } v) return;
        string[] Row(string k) => [.. v.GetProperty(k).EnumerateArray().Take(2).Select(x => x.ValueKind == JsonValueKind.Null ? "(none)" : x.GetString()!)];
        string[] Menu(string k) => Strings(v.GetProperty(k)[2]);
        Assert.Equal(["2 selected", "Add to the pool"], Row("fits"));
        Assert.Equal(["triage-again", "move"], Menu("fits"));
        Assert.Equal(["2 selected", "(none)"], Row("mixed"));
        Assert.Equal(["1 selected", "(none)"], Row("allIn"));
        Assert.Equal(["triage-again", "remove-from-pool"], Menu("allIn"));
        Assert.Equal(["2 selected", "(none)"], Row("closed"));
        Assert.Equal(["2 selected", "(none)"], Row("unknown"));
    }

    [Fact]
    public void The_new_Tasks_files_use_only_the_bt_family()
    {
        foreach (var file in new[] { "tasks-actions.js", "tasks-table.js", "closemerged.js", "tasks-filter.js" })
            Assert.Empty(OldButtonClassGuardTests.OldClassesUsed(WwwrootFiles.Read("js/" + file)));
    }
}
