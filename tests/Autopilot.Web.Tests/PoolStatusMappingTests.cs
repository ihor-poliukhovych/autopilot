using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real status mapping of the Pool page (js/poolstatus.js, a module without DOM code) in Node, with
/// the status JSON the API sends. The tests do nothing on a machine without Node.
/// </summary>
public sealed class PoolStatusMappingTests
{
    private static JsonElement? Eval(string expression)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/poolstatus.js")).AbsoluteUri;
        var script = $"import * as m from '{module}'; console.log(JSON.stringify({expression}));";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }

        using (var process = started ?? throw new InvalidOperationException("node did not start"))
        {
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
    }

    [Fact]
    public void A_local_draft_is_shown_as_a_local_branch_not_pushed_and_PRs_go_to_main_only_when_the_publisher_pushes()
    {
        var now = DateTimeOffset.UtcNow;
        var draft = new Autopilot.Core.Runs.RunRecord(1, "shop", "7", null, now, now, "published", "passed", false, true, null, null, "autopilot/7", "ok");
        var pushed = draft with { Id = 2, WorkItemId = "8", Branch = "autopilot/8", PullRequest = "https://github.com/acme/w/pull/3" };
        var merged = draft with { Id = 3, WorkItemId = "9", Branch = "autopilot/9" };
        var titles = new Dictionary<string, string> { ["7"] = "Fix it" };
        var local = new Autopilot.Core.Config.AutopilotConfig();
        var github = local with { Modules = new Autopilot.Core.Config.ModulesConfig { Publisher = new Autopilot.Core.Config.ModuleConfig { Type = "github" } } };

        // Only tasks merged into an integration branch are left out; a task with a TaskMerged event but no integration branch is not in this set.
        var onLocal = PoolPublisherView.For(local, [draft, pushed, merged], new HashSet<string> { "9" }, titles);
        var onGithub = PoolPublisherView.For(github, [draft, pushed, merged], new HashSet<string> { "9" }, titles);
        var noIntegration = PoolPublisherView.For(github, [draft, pushed, merged], new HashSet<string>(), titles);
        Assert.Equal(["7", "9"], noIntegration.LocalDrafts.Select(d => d.Id));

        Assert.False(onLocal.Pushes);
        Assert.False(onLocal.CanPublish);
        var shown = Assert.Single(onLocal.LocalDrafts);
        Assert.Equal("local branch autopilot/7, not pushed", shown.Text);
        Assert.True(onGithub.Pushes);
        Assert.True(onGithub.CanPublish);
    }

    [Fact]
    public void Waiting_pull_requests_are_ordered_high_win_first_then_low_risk_and_merged_ones_are_left_out()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            static Autopilot.Core.ChangeRatings R(string win, string risk) => new(new Autopilot.Core.ChangeRating(win, "w"), new Autopilot.Core.ChangeRating(risk, "r"));
            var store = new Autopilot.Core.PullRequests.ChangeRatingStore(folder);
            store.Set("1", R("low", "low"));
            store.Set("2", R("high", "high"));
            store.Set("3", R("high", "low"));
            store.Set("4", R("medium", "low"));
            store.Set("5", R("high", "medium"));
            store.Set("6", R("high", "low"));
            store.Set("7", new Autopilot.Core.ChangeRatings(null, null));

            var views = PoolRatingView.For(store, new HashSet<string> { "6" }, new Dictionary<string, string> { ["3"] = "Best" });

            Assert.Equal(["3", "5", "2", "4", "1", "7"], views.Select(v => v.Id));
            Assert.Equal("Best", views[0].Title);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void The_pool_status_lists_the_auto_merge_decision_of_each_task_as_on_or_off_with_its_reason()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new Autopilot.Core.PullRequests.AutoMergeStore(folder);
            store.Set("7", new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on: checks decide"));
            store.Set("8", new Autopilot.Core.PullRequests.AutoMergeDecision(false, "not auto-merged: the change touches a risk path (src/Security/a.cs)"));

            var views = PoolAutoMergeView.For(store, new Dictionary<string, string> { ["7"] = "Fix it" }).ToDictionary(v => v.Id);

            Assert.True(views["7"].On);
            Assert.Equal("Fix it", views["7"].Title);
            Assert.False(views["8"].On);
            Assert.Contains("src/Security/a.cs", views["8"].Reason, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void An_interrupted_slot_shows_Interrupted_with_warn_tone_and_is_not_counted_as_working()
    {
        var pill = Eval("(() => { const p = m.rowPill({ readiness: 'ready' }, { state: 'interrupted' }); return p.text + ':' + p.tone; })()");
        var running = Eval("(() => { const p = m.rowPill({ readiness: 'ready' }, { state: 'running' }); return p.text + ':' + p.tone; })()");
        var counts = Eval("m.slotCounts({ slots: [{ state: 'running' }, { state: 'interrupted' }, { state: 'waiting' }] })");
        var text = Eval("m.interruptedText({ since: '2026-01-01T10:00:00Z' }, new Date('2026-01-01T10:05:30Z'))");
        var fallback = Eval("m.interruptedText({ since: null, detail: 'The run was interrupted.' })");
        if (pill is null) return;
        Assert.Equal("Interrupted:warn", pill.Value.GetString());
        Assert.Equal("Running:run", running!.Value.GetString());
        Assert.Equal("""{"working":1,"waiting":1,"interrupted":1}""", counts!.Value.GetRawText());
        Assert.Equal("no sign of life 5 min ago", text!.Value.GetString());
        Assert.Equal("The run was interrupted.", fallback!.Value.GetString());
    }

    [Fact]
    public void A_pool_that_died_with_tasks_left_over_says_it_stopped_not_running()
    {
        var dead = Eval("m.summarySentence({ status: 'Running', poolAlive: false, leftOver: 4, slots: [{ id: '1', state: 'interrupted' }], parked: [], integration: { merges: [] } })");
        var live = Eval("m.summarySentence({ status: 'Running', poolAlive: true, leftOver: 0, slots: [{ id: '1', state: 'running' }, { id: '2', state: 'running' }], parked: [], integration: { merges: [] } })");
        if (dead is null || live is null) return;
        Assert.StartsWith("Pool stopped: 4 tasks left over;", dead.Value.GetString());
        Assert.DoesNotContain("Running:", dead.Value.GetString());
        Assert.StartsWith("Running: 2 tasks;", live.Value.GetString());
    }

    [Fact]
    public void Put_back_posts_to_the_endpoint_and_reloads_the_page()
    {
        var result = Eval("""
            await (async () => {
              const log = [];
              await m.putBack('demo', '7', { post: async url => { log.push('post ' + url); }, reload: async () => { log.push('reload'); }, toast: () => log.push('toast') });
              return log;
            })()
            """);
        if (result is null) return;
        Assert.Equal("""["post /projects/demo/pool/interrupted/7/put-back","reload"]""", result.Value.GetRawText());

        var pool = File.ReadAllText(WwwrootFiles.FullPath("js/pool.js"));
        Assert.Contains("putBack(key, row.id", pool, StringComparison.Ordinal);
        Assert.Contains("'Put back'", pool, StringComparison.Ordinal);
        Assert.Contains("v.action === 'putback' ? h('button'", pool, StringComparison.Ordinal);
    }

    [Fact]
    public void Sub_statuses_become_small_chips()
    {
        var chips = Eval("m.subChips({ status: 'Running', subStatus: 'Working', slots: [{ state: 'running' }, { state: 'running' }, { state: 'waiting' }], queue: [] }).chips.map(c => c.text)");
        var paused = Eval("m.subChips({ status: 'Running', subStatus: 'PausedBudget', slots: [], queue: [] }).chips.map(c => c.text)");
        var review = Eval("m.subChips({ status: 'Reviewing', subStatus: 'Judge', slots: [], queue: [] }).chips.map(c => c.text)");
        if (chips is null || paused is null || review is null) return;
        Assert.Equal(["2 working", "1 waiting for a slot"], chips.Value.EnumerateArray().Select(c => c.GetString()!));
        Assert.Equal(["paused: usage limit reached"], paused.Value.EnumerateArray().Select(c => c.GetString()!));
        Assert.Equal(["judging"], review.Value.EnumerateArray().Select(c => c.GetString()!));
    }

    [Fact]
    public void An_app_container_warning_becomes_an_amber_chip_and_a_timeline_entry()
    {
        var chips = Eval("m.subChips({ status: 'Running', subStatus: 'Working', slots: [], queue: [], warning: 'started inside an app container: builds may fail' }).chips.map(c => c.text + ':' + c.tone)");
        var none = Eval("m.subChips({ status: 'Running', subStatus: 'Working', slots: [], queue: [] }).chips.map(c => c.text)");
        var entry = Eval("m.eventView({ event: 'AppContainerWarning', detail: 'x' })");
        if (chips is null || none is null || entry is null) return;
        Assert.Equal(["working:run", "started inside an app container: builds may fail:need"], chips.Value.EnumerateArray().Select(c => c.GetString()!));
        Assert.Equal(["working"], none.Value.EnumerateArray().Select(c => c.GetString()!));
        Assert.Equal("Started inside an app container: builds may fail", entry.Value.GetProperty("text").GetString());
        Assert.Equal("bad", entry.Value.GetProperty("tone").GetString());
    }

    [Fact]
    public void A_settings_file_changed_after_the_run_started_gives_the_page_a_note_of_its_own()
    {
        var changed = Eval("m.settingsChangedNote({ status: 'Running', subStatus: 'Working', slots: [], queue: [], settingsChangedAfterStart: true })");
        var unchanged = Eval("m.settingsChangedNote({ status: 'Running', subStatus: 'Working', slots: [], queue: [], settingsChangedAfterStart: false })");
        var chips = Eval("m.subChips({ status: 'Running', subStatus: 'Working', slots: [], queue: [], settingsChangedAfterStart: true }).chips.map(c => c.text)");
        if (changed is null || unchanged is null || chips is null) return;
        Assert.StartsWith("autopilot.json changed after this pool run started", changed.Value.GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unchanged.Value.ValueKind);
        // the Pool page shows only the first chip, so the note must not depend on the chips
        Assert.Equal(["working"], chips.Value.EnumerateArray().Select(c => c.GetString()!));
    }

    [Fact]
    public void The_pill_says_not_running_when_no_run_holds_the_project()
    {
        var idle = Eval("m.statePill({ status: 'Running' }, false).text");
        var live = Eval("m.statePill({ status: 'Running' }, true).text");
        var fresh = Eval("m.statePill({ status: 'Planned' }, false).text");
        if (idle is null || live is null || fresh is null) return;
        Assert.Equal("Not running", idle.Value.GetString());
        Assert.Equal("Running", live.Value.GetString());
        Assert.Equal("Not started", fresh.Value.GetString());
    }

    [Fact]
    public void Issue_493_the_done_count_keeps_the_release_merges_when_the_next_run_starts()
    {
        const string Branches = "integration: { branch: 'old', merges: [{ workItemId: '1' }, { workItemId: '2' }] }, releaseIntegrations: [{ release: '2.0', integration: { branch: 'rel', merges: [{ workItemId: '3' }] } }]";
        var before = Eval($"m.progressSegments({{ {Branches}, timeline: [{{ event: 'TaskMerged', taskId: '3' }}], queue: [{{ id: '4' }}] }})");
        var started = Eval($"m.progressSegments({{ {Branches}, timeline: [], queue: [{{ id: '4' }}] }})");
        var roles = Eval($"[m.projectBranchRole({{ {Branches}, release: '2.0' }}), m.projectBranchRole({{ {Branches}, release: null }}), "
            + "m.projectBranchRole({ integration: { branch: 'old', merges: [] }, release: '2.0', releaseIntegrations: [{ release: '2.0' }] })]");
        if (before is null || started is null || roles is null) return;

        Assert.Equal((3, 4), (before.Value.GetProperty("done").GetInt32(), before.Value.GetProperty("total").GetInt32()));
        Assert.Equal((3, 4), (started.Value.GetProperty("done").GetInt32(), started.Value.GetProperty("total").GetInt32()));
        Assert.Equal("""["earlier","current","hidden"]""", roles.Value.GetRawText());
    }

    [Fact]
    public void Progress_segments_add_up_and_the_stat_line_has_the_agent_runs()
    {
        var status = "{ status: 'Running', progress: { done: 3, total: 4, parked: 1 }, agentRunsToday: 14, settings: { maxAgentRuns: 40 }, parked: [{}], "
            + "slots: [{ state: 'running' }, { state: 'running' }], "
            + "queue: [{ readiness: 'ready' }, { readiness: 'ready' }, { readiness: 'ready' }, { readiness: 'parked' }, { readiness: 'not triaged' }] }";
        var seg = Eval($"m.progressSegments({status})");
        var line = Eval($"m.statLine({status})");
        if (seg is null || line is null) return;
        Assert.Equal(3, seg.Value.GetProperty("done").GetInt32());
        Assert.Equal(2, seg.Value.GetProperty("running").GetInt32());
        Assert.Equal(1, seg.Value.GetProperty("waiting").GetInt32());
        Assert.Equal(2, seg.Value.GetProperty("queued").GetInt32());
        Assert.Equal(8, seg.Value.GetProperty("total").GetInt32());
        Assert.Equal("agent runs used: 14 of 40 (run budget)", line.Value.GetProperty("right")[0].GetString());
        Assert.Equal("3 done", line.Value.GetProperty("tasks")[0].GetString());
        Assert.Equal(" (3 in this run)", line.Value.GetProperty("tasks")[1].GetString());
        Assert.Contains("1 waiting for you", line.Value.GetProperty("tasks")[2].GetString());
        Assert.False(string.IsNullOrWhiteSpace(line.Value.GetProperty("titles").GetProperty("tasks").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(line.Value.GetProperty("titles").GetProperty("right").GetString()));
    }

    [Fact]
    public void Finished_work_counts_even_with_no_active_run()
    {
        var status = "{ status: 'Planned', progress: { done: 0, total: 0, parked: 0 }, agentRunsToday: 268, settings: { maxAgentRuns: 500 }, queue: [], "
            + "integration: { merges: [{ workItemId: '1' }, { workItemId: '2' }, { workItemId: '3' }] } }";
        var line = Eval($"m.statLine({status})");
        var seg = Eval($"m.progressSegments({status})");
        if (line is null || seg is null) return;
        Assert.Equal("3 done", line.Value.GetProperty("tasks")[0].GetString());
        Assert.Equal(" (0 in this run)", line.Value.GetProperty("tasks")[1].GetString());
        Assert.Equal("agent runs used: 268 of 500 (run budget)", line.Value.GetProperty("right")[0].GetString());
        Assert.Equal(3, seg.Value.GetProperty("done").GetInt32());
    }

    [Fact]
    public void A_task_merged_in_this_run_is_counted_once()
    {
        var status = "{ status: 'Running', progress: { done: 2, total: 5, parked: 0 }, queue: [], "
            + "timeline: [{ event: 'TaskMerged', taskId: '3' }, { event: 'TaskMerged', taskId: '4' }], "
            + "integration: { merges: [{ workItemId: '1' }, { workItemId: '2' }, { workItemId: '3' }, { workItemId: '4' }] } }";
        var line = Eval($"m.statLine({status})");
        if (line is null) return;
        Assert.Equal("4 done", line.Value.GetProperty("tasks")[0].GetString());
        Assert.Equal(" (2 in this run)", line.Value.GetProperty("tasks")[1].GetString());
    }

    [Fact]
    public void Readiness_labels_are_plain_words_with_a_tooltip_and_needs_your_answer_links_to_the_inbox()
    {
        var chips = Eval("m.readinessChips(m.readinessCounts([{ readiness: 'ready' }, { readiness: 'ready' }, { readiness: 'waits for 4' }, { readiness: 'not triaged' }, { readiness: 'needs an answer' }]))");
        var none = Eval("m.readinessChips(m.readinessCounts([]))");
        if (chips is null || none is null) return;
        var list = chips.Value.EnumerateArray().ToList();
        Assert.Equal(["2 ready to start", "1 waiting for a dependency", "1 waiting for triage", "1 needs your answer"], list.Select(c => c.GetProperty("text").GetString()!));
        Assert.All(list, c => Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("title").GetString())));
        Assert.Equal("inbox", list[3].GetProperty("link").GetString());
        Assert.False(list[0].TryGetProperty("link", out _));
        Assert.Empty(none.Value.EnumerateArray());
    }

    [Fact]
    public void Waiting_for_you_names_where_the_tasks_are()
    {
        var parked = Eval("m.waitingPlace({ status: 'Running', parked: [{}, {}, {}] })");
        var run = Eval("m.waitingPlace({ status: 'NeedsPerson', parked: [] })");
        var none = Eval("m.waitingPlace({ status: 'Running', parked: [] })");
        var line = Eval("m.statLine({ status: 'Running', parked: [{}, {}, {}], queue: [] }).tasks.join('')");
        if (parked is null || run is null || none is null || line is null) return;
        Assert.Equal("3 tasks parked in the queue below", parked.Value.GetString());
        Assert.Equal("the run needs your decision", run.Value.GetString());
        Assert.Equal("", none.Value.GetString());
        Assert.Contains("3 waiting for you: 3 tasks parked in the queue below", line.Value.GetString());
    }

    [Fact]
    public void A_person_pause_is_paused_in_the_pill_and_the_chips_not_cancelled()
    {
        var status = "{ status: 'Paused', subStatus: 'finishing current tasks', pause: { reason: 'Paused by a person' }, parked: [], queue: [], slots: [{ id: '7', state: 'running' }] }";
        var pill = Eval($"m.statePill({status}, true).text");
        var chips = Eval($"m.subChips({status})");
        if (pill is null || chips is null) return;
        Assert.Equal("Paused", pill.Value.GetString());
        Assert.Equal("Running", chips.Value.GetProperty("lead").GetString());
        Assert.Equal(["finishing current tasks"], chips.Value.GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("text").GetString()!));
    }

    [Fact]
    public void A_working_run_offers_Pause_pool()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("post(`${base(key)}/pool/pause`)", js);
        Assert.Contains("line.pause ? h('button', { type: 'button', class: 'bt', 'data-action': 'pause'", js); // #858: "Pause", outlined
        Assert.Contains("'Pause')", js);
    }

    [Fact]
    public void A_run_started_from_the_CLI_shows_one_state_in_the_pill_and_the_counts()
    {
        // The CLI run holds the project lock and works a task, but wrote no events: the status is still Planned.
        var status = "{ status: 'Planned', progress: { done: 0, total: 0, parked: 0 }, parked: [], timeline: [], "
            + "slots: [{ id: '7', state: 'running' }], queue: [{ readiness: 'ready' }], integration: { merges: [{ workItemId: '1' }] } }";
        var pill = Eval($"m.statePill({status}, true)");
        var summary = Eval($"m.summarySentence({status})");
        var line = Eval($"m.statLine({status}).tasks[0]");
        if (pill is null || summary is null || line is null) return;
        Assert.Equal("Running", pill.Value.GetProperty("text").GetString());
        Assert.StartsWith("Running: 1 task; 1 merged", summary.Value.GetString());
        Assert.Equal("1 done", line.Value.GetString());
    }

    [Fact]
    public void Tasks_merged_into_the_base_branch_without_an_integration_branch_are_done()
    {
        // No integration branch: no merges list, an earlier run merged 2 tasks, the latest run has no events.
        var status = "{ status: 'Planned', progress: { done: 0, total: 0, parked: 0 }, queue: [], timeline: [], "
            + "integration: { enabled: false, branch: null, merges: [] }, mergedTaskIds: ['10', '11'] }";
        var line = Eval($"m.statLine({status}).tasks.slice(0, 2).join('')");
        Assert.Equal("2 done (0 in this run)", line!.Value.GetString());
    }

    [Fact]
    public void A_task_that_is_merged_and_still_in_the_queue_is_counted_once_in_the_strip()
    {
        var status = "{ status: 'Running', progress: { done: 0, total: 0, parked: 0 }, "
            + "queue: [{ id: '1', readiness: 'ready' }, { id: '2', readiness: 'ready' }], integration: { merges: [{ workItemId: '1' }, { workItemId: '5' }] } }";
        var seg = Eval($"m.progressSegments({status})");
        Assert.Equal(2, seg!.Value.GetProperty("done").GetInt32());
        Assert.Equal(1, seg.Value.GetProperty("queued").GetInt32());
        Assert.Equal(3, seg.Value.GetProperty("total").GetInt32());
    }

    [Fact]
    public void The_chips_and_estimate_use_the_same_effective_state_as_the_pill()
    {
        // A CLI run: status still Planned, but the project is busy. Everything must read it as Running.
        var status = "{ status: 'Planned', busy: true, progress: { done: 0, total: 0, parked: 0 }, parked: [], slots: [], queue: [{ readiness: 'ready' }], agentRunsToday: 0 }";
        var effective = Eval($"m.effectiveStatus({status})");
        var chips = Eval($"m.subChips({status}).chips.map(c => c.text)");
        var right = Eval($"m.statLine({status}).right.join('')");
        Assert.Equal("Running", effective!.Value.GetString());
        Assert.Equal(["working"], chips!.Value.EnumerateArray().Select(c => c.GetString()!));
        Assert.StartsWith("agent runs used:", right!.Value.GetString());
    }

    [Fact]
    public void An_idle_pool_shows_an_estimate_of_agent_runs()
    {
        var line = Eval("m.statLine({ status: 'Planned', progress: { done: 0, total: 0, parked: 0 }, agentRunsToday: 0, queue: Array.from({ length: 8 }, () => ({ readiness: 'ready' })) }).right.join('')");
        if (line is null) return;
        Assert.Equal("Estimate: about 16 agent runs", line.Value.GetString());
    }

    [Fact]
    public void Queue_shows_five_rows_and_the_rest_behind_Show_more()
    {
        var capped = Eval("(() => { const w = m.queueWindow(Array.from({ length: 8 }, (_, i) => i), false); return [w.visible.length, w.hidden, w.canCollapse]; })()");
        var open = Eval("(() => { const w = m.queueWindow(Array.from({ length: 8 }, (_, i) => i), true); return [w.visible.length, w.hidden, w.canCollapse]; })()");
        var exact = Eval("(() => { const w = m.queueWindow(Array.from({ length: 5 }, (_, i) => i), false); return [w.visible.length, w.hidden, w.canCollapse]; })()");
        if (capped is null || open is null || exact is null) return;
        Assert.Equal("5,3,False", string.Join(",", capped.Value.EnumerateArray().Select(e => e.ToString())));
        Assert.Equal("8,0,True", string.Join(",", open.Value.EnumerateArray().Select(e => e.ToString())));
        Assert.Equal("5,0,False", string.Join(",", exact.Value.EnumerateArray().Select(e => e.ToString())));
        Assert.Equal(5, Eval("m.QUEUE_CAP")!.Value.GetInt32());
    }

    [Fact]
    public void A_queue_row_shows_one_status_word_in_one_tone()
    {
        var pills = Eval("[m.rowPill({ readiness: 'ready' }), m.rowPill({ readiness: 'needs an answer' }), m.rowPill({ readiness: 'parked' }), m.rowPill({ readiness: 'waits for 4' }), m.rowPill({ readiness: 'ready' }, { state: 'running' })].map(p => p.text + ':' + p.tone)");
        if (pills is null) return;
        Assert.Equal(["Ready:ok", "Needs an answer:need", "Waiting for you:need", "Waits for #4:idle", "Running:run"], pills.Value.EnumerateArray().Select(e => e.GetString()!));
    }

    [Fact]
    public void Events_read_as_text_with_a_tone_newest_first()
    {
        var one = Eval("[m.eventView({ event: 'TaskMerged', taskId: '103', detail: 'merged' }), m.eventView({ event: 'TaskParked', taskId: '105', detail: 'rules' }), m.eventView({ event: 'Start' })].map(v => v.text + ':' + v.tone)");
        var order = Eval("m.eventWindow([{ event: 'a' }, { event: 'b' }, { event: 'c' }], false, 2)");
        if (one is null || order is null) return;
        Assert.Equal(["#103 merged into the integration branch:ok", "#105 needs you: rules:need", "The run started:run"], one.Value.EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(["c", "b"], order.Value.GetProperty("rows").EnumerateArray().Select(e => e.GetProperty("event").GetString()!));
        Assert.Equal(1, order.Value.GetProperty("hidden").GetInt32());
    }

    [Fact]
    public void Nothing_is_marked_as_changed_unless_the_settings_carry_their_defaults()
    {
        var none = Eval("m.overrides({ concurrency: 2, stopAtUsagePercent: 80 })");
        var some = Eval("m.overrides({ concurrency: 2, stopAtUsagePercent: 80, defaults: { concurrency: 3, stopAtUsagePercent: 80 } })");
        if (none is null || some is null) return;
        Assert.Empty(none.Value.EnumerateObject());
        Assert.Equal(3, some.Value.GetProperty("concurrency").GetInt32());
        Assert.False(some.Value.TryGetProperty("stopAtUsagePercent", out _));
    }
}
