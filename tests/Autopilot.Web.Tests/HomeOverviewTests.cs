using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The home overview (task 1221): the rules of a card, and GET /api/overview, one read for every project.</summary>
public sealed class HomeOverviewTests(NodeRunner node) : IClassFixture<NodeRunner>
{
    private readonly NodeRunner _node = node;

    private static ProjectOverview Card(string name, string state = ProjectOverviewRules.Stopped, int needs = 0, DateTimeOffset? last = null) =>
        new(name.ToLowerInvariant(), name) { State = state, NeedCount = needs, LastRun = last };

    [Fact]
    public void Percent_is_closed_out_of_all_rounded_down_and_absent_without_tasks()
    {
        Assert.Equal(75, ProjectOverviewRules.Percent(3, 4));
        Assert.Equal(99, ProjectOverviewRules.Percent(199, 200));
        Assert.Equal(100, ProjectOverviewRules.Percent(4, 4));
        Assert.Null(ProjectOverviewRules.Percent(0, 0));
        var card = new ProjectOverview("a", "A") { Closed = 3, Total = 4 };
        Assert.Equal((75, 1), (card.Percent, card.Left));
        Assert.Null(new ProjectOverview("b", "B").Percent);
    }

    [Fact]
    public void The_state_of_the_pool_is_one_of_five_words_and_Start_or_Resume_shows_only_with_something_to_start()
    {
        Assert.Equal("No tasks yet", ProjectOverviewRules.StateOf(0, 0, false, false));
        Assert.Equal("Running", ProjectOverviewRules.StateOf(1, 4, true, false));
        Assert.Equal("Paused by you", ProjectOverviewRules.StateOf(1, 4, false, true));
        Assert.Equal("All done", ProjectOverviewRules.StateOf(4, 4, false, false));
        Assert.Equal("Stopped", ProjectOverviewRules.StateOf(1, 4, false, false));
        Assert.Equal("start", ProjectOverviewRules.ActionOf("Stopped", 2));
        Assert.Equal("resume", ProjectOverviewRules.ActionOf("Paused by you", 2));
        Assert.Null(ProjectOverviewRules.ActionOf("Stopped", 0));
        Assert.Null(ProjectOverviewRules.ActionOf("Running", 5));
    }

    [Fact]
    public void Failed_items_are_red_and_decisions_are_amber()
    {
        var at = DateTimeOffset.UtcNow;
        Assert.Equal("warn", ProjectOverviewRules.ToneOf(new InboxItem(InboxKinds.Question, "1", "Q", at, null, null)));
        Assert.Equal("bad", ProjectOverviewRules.ToneOf(new InboxItem(InboxKinds.Parked, "2", "P", at, "Gate rejected the change", null)));
        Assert.Equal("warn", ProjectOverviewRules.ToneOf(new InboxItem(InboxKinds.Parked, "3", "P", at, "Waits for your approval", null)));
        Assert.Equal("bad", ProjectOverviewRules.ToneOf(new InboxItem(InboxKinds.Schedule, "4", "S", at, null, null)));
    }

    [Fact]
    public void Cards_that_need_a_person_come_first_then_running_pools_then_the_rest_by_last_activity()
    {
        var day = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var order = ProjectOverviewRules.Order([
            Card("Old", last: day), Card("New", last: day.AddDays(3)), Card("Runs", ProjectOverviewRules.Running, last: day.AddDays(-9)),
            Card("Waits", needs: 2, last: day.AddDays(-30)), Card("Runs and waits", ProjectOverviewRules.Running, needs: 1)]);
        Assert.Equal(["Waits", "Runs and waits", "Runs", "New", "Old"], order.Select(c => c.Name));
    }

    private const string Cards = """
        const at = new Date().toISOString();
        const pool = (n) => ({ inWork: 0, waiting: 0, onHold: 0, readyToMerge: 0, updatedAt: at, ...n });
        const card = (key, c) => ({ key, name: key, state: 'Stopped', closed: 0, total: 0, percent: null, left: 0, needCount: 0, needs: [], pool: pool({}), slots: [], lastRun: null, action: null, big: false, error: null, ...c });
        const need = (i, tone = 'warn') => ({ kind: 'question', id: String(i), title: 'Question ' + i, createdAt: at, label: 'Question', tone, button: 'Answer', href: '#/p/big/inbox' });
        const overview = {
          totals: { need: 5, runningPools: 1, inWork: 2, waiting: 21 },
          projects: [
            card('big', { state: 'Running', closed: 193, total: 220, percent: 87, left: 27, needCount: 5, needs: [need(1), need(2), need(3, 'bad')], big: true,
              missingSchedules: ['prompt schedule weekly'], reinstallCommand: 'autopilot schedule reinstall --project big --yes',
              pool: pool({ inWork: 2, waiting: 21, onHold: 3, readyToMerge: 0 }), slots: [{ id: '207', title: 'Login: lock after five attempts', step: 'checks', minutes: 0 }] }),
            card('three-of-four', { closed: 3, total: 4, percent: 75, left: 1, pool: pool({ waiting: 1 }), action: 'start', lastRun: '2026-12-20T10:00:00Z' }),
            card('empty', { state: 'No tasks yet', missingSchedules: ['night schedule'], reinstallCommand: 'autopilot schedule reinstall --project empty --yes' }),
            card('nearly', { closed: 199, total: 200, percent: 99, left: 1 }),
            card('broken', { error: 'autopilot.json is not valid JSON' }),
          ],
        };
        const env = await import('{ENV}');
        const e = env.install({ routes: (m, p) => (p === '/overview' ? overview : undefined) });
        const view = e.element('div');
        const projects = await import('{PROJECTS}');
        const stop = await projects.render({ view, state: { workspace: 'w', projects: overview.projects.map(p => ({ key: p.key })) }, go() {} });
        const by = key => view.querySelector(`[data-project="${key}"]`);
        const text = el => el.textContent;
        """;

    private static string Script(string body) => Cards.Replace("{ENV}", NodeRunner.TestFile("js/page-env.mjs")).Replace("{PROJECTS}", NodeRunner.Wwwroot("js/projects.js")) + body;

    [Fact]
    public void The_cards_show_progress_the_pool_the_three_needs_and_an_error_apart_and_the_page_makes_one_request()
    {
        if (_node.RunJson(Script("""
            await stop();
            console.log(JSON.stringify({
              calls: e.calls,
              big: { numbers: by('big').querySelectorAll('[data-part="pool-numbers"] b').length, slots: by('big').querySelectorAll('[data-part="slot"]').length,
                needs: by('big').querySelectorAll('[data-part="need"]').map(n => n.getAttribute('data-tone')), more: text(by('big').querySelector('[data-part="more"]')),
                head: text(by('big').querySelector('[data-part="need-count"]')), progress: text(by('big').querySelector('[data-part="progress"]')) },
              small: { counts: text(by('three-of-four').querySelector('[data-part="counts"]')), progress: text(by('three-of-four').querySelector('[data-part="progress"]')),
                numbers: by('three-of-four').querySelectorAll('[data-part="pool-numbers"]').length, action: by('three-of-four').querySelector('[data-part="action"]').getAttribute('href') },
              empty: { bar: by('empty').querySelectorAll('[data-part="progress"]').length, numbers: by('empty').querySelectorAll('[data-part="pool-numbers"]').length, last: text(by('empty').querySelector('[data-part="last-run"]')), action: by('empty').querySelectorAll('[data-part="action"]').length },
              nearly: text(by('nearly').querySelector('[data-part="progress"]')),
              missing: ['big', 'empty', 'nearly'].map(k => by(k).querySelectorAll('[data-part="missing-schedules"]').map(text)),
              error: text(by('broken').querySelector('[data-part="error"]')), cards: view.querySelectorAll('[data-part="card"]').length,
              summary: text(view.querySelector('[data-part="summary"]')), needsButton: view.querySelectorAll('a[href="#/needs"]').length }));
            """)) is not { } r) return;
        Assert.Equal(["GET /overview"], r.GetProperty("calls").EnumerateArray().Select(x => x.GetString()));
        var big = r.GetProperty("big");
        Assert.Equal(4, big.GetProperty("numbers").GetInt32());
        Assert.Equal(1, big.GetProperty("slots").GetInt32());
        Assert.Equal(["warn", "warn", "bad"], big.GetProperty("needs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("and 2 more", big.GetProperty("more").GetString());
        Assert.Equal("5 need you", big.GetProperty("head").GetString());
        Assert.Equal("87%", big.GetProperty("progress").GetString());
        var small = r.GetProperty("small");
        Assert.Equal("3 done1 left", small.GetProperty("counts").GetString());
        Assert.Equal("75%", small.GetProperty("progress").GetString());
        Assert.Equal(1, small.GetProperty("numbers").GetInt32());
        Assert.Equal("#/p/three-of-four/pool/run", small.GetProperty("action").GetString());
        var empty = r.GetProperty("empty");
        Assert.Equal(0, empty.GetProperty("bar").GetInt32());
        Assert.Equal(0, empty.GetProperty("numbers").GetInt32());
        Assert.Equal(0, empty.GetProperty("action").GetInt32());
        Assert.Equal("Never run", empty.GetProperty("last").GetString());
        Assert.Equal("99%", r.GetProperty("nearly").GetString());
        var missing = r.GetProperty("missing").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetString()).ToArray()).ToArray();
        Assert.Single(missing[0]);
        Assert.Contains("prompt schedule weekly", missing[0][0]);
        Assert.Contains("autopilot schedule reinstall --project big --yes", missing[0][0]);
        Assert.Single(missing[1]);
        Assert.Contains("night schedule", missing[1][0]);
        Assert.Contains("autopilot schedule reinstall --project empty --yes", missing[1][0]);
        Assert.Empty(missing[2]);
        Assert.Contains("not valid JSON", r.GetProperty("error").GetString());
        Assert.Equal(5, r.GetProperty("cards").GetInt32());
        Assert.Equal("5 things wait for you. 1 pool works on 2 tasks, 21 more tasks wait.", r.GetProperty("summary").GetString());
        Assert.Equal(0, r.GetProperty("needsButton").GetInt32());
    }

    [Fact]
    public void The_page_reads_again_by_itself_and_changes_the_drawn_card_in_place()
    {
        if (_node.RunJson(Script("""
            const first = by('big');
            overview.projects[0].needCount = 6;
            await e.tick();
            const head = text(by('big').querySelector('[data-part="need-count"]'));
            await stop();
            console.log(JSON.stringify({ kept: by('big') === first, head, reads: e.count('GET /overview'), live: e.intervals.filter(t => t.live).length }));
            """)) is not { } r) return;
        Assert.True(r.GetProperty("kept").GetBoolean());
        Assert.Equal("6 need you", r.GetProperty("head").GetString());
        Assert.Equal(2, r.GetProperty("reads").GetInt32());
        Assert.Equal(0, r.GetProperty("live").GetInt32());
    }

    [Fact]
    public void A_refresh_that_changes_and_reorders_the_cards_leaves_the_focus_where_it_was()
    {
        if (_node.RunJson(Script("""
            const button = by('big').querySelectorAll('[data-part="need"] a.ov-btn')[1];
            button.focus();
            overview.projects[0].slots.push({ id: '208', title: 'Another', step: 'coding', minutes: 3 });
            overview.projects[0].needs.shift();
            overview.projects.reverse();
            await e.tick();
            const now = by('big').querySelectorAll('[data-part="need"] a.ov-btn')[0];
            const order = view.querySelectorAll('[data-part="card"]').map(c => c.getAttribute('data-project'));
            await stop();
            console.log(JSON.stringify({ same: now === button, focused: document.activeElement === button, order, slots: by('big').querySelectorAll('[data-part="slot"]').length }));
            """)) is not { } r) return;
        Assert.True(r.GetProperty("same").GetBoolean());
        Assert.True(r.GetProperty("focused").GetBoolean());
        Assert.Equal(["broken", "nearly", "empty", "three-of-four", "big"], r.GetProperty("order").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(2, r.GetProperty("slots").GetInt32());
    }

    [Fact]
    public void Alerts_of_the_workspace_stand_once_above_the_cards_and_only_the_first_Answer_is_the_main_button()
    {
        if (_node.RunJson(Script("""
            await stop();
            overview.alerts = [{ kind: 'self-update', id: 'self-update', title: 'The self-update needs a look', createdAt: at, label: 'Failed', tone: 'bad', button: 'Open', href: '#/p/big/inbox', ref: null }];
            const other = e.element('div');
            const stop2 = await projects.render({ view: other, state: { workspace: 'w', projects: [{ key: 'big' }] }, go() {} });
            await stop2();
            const alert = other.querySelector('[data-part="alerts"]');
            console.log(JSON.stringify({ alerts: other.querySelectorAll('[data-part="alerts"]').length, rows: alert.querySelectorAll('[data-part="need"]').length, words: text(alert),
              main: other.querySelectorAll('a.main').length, answers: other.querySelectorAll('[data-part="need"] a.ov-btn').length }));
            """)) is not { } r) return;
        Assert.Equal(1, r.GetProperty("alerts").GetInt32());
        Assert.Equal(1, r.GetProperty("rows").GetInt32());
        Assert.DoesNotContain("#self-update", r.GetProperty("words").GetString());
        Assert.Equal(1, r.GetProperty("main").GetInt32());
        Assert.Equal(4, r.GetProperty("answers").GetInt32());
    }

    [Fact]
    public void Ages_have_one_unit_counts_a_thousands_separator_and_a_long_workspace_path_is_cut()
    {
        if (_node.RunJson("""
            const m = await import('{MODEL}');
            const now = Date.parse('2026-12-20T12:00:00Z');
            console.log(JSON.stringify([m.ageText('2026-12-20T07:00:00Z', now), m.ageText('2026-12-18T07:00:00Z', now), m.ageText('2026-12-20T11:46:00Z', now),
              m.countText(1193), m.shortPath('/srv/some/very/long/folder/of/a/workspace/autopilot'), m.shortPath('/tmp/ws'), m.needYouText(1)]));
            """.Replace("{MODEL}", NodeRunner.Wwwroot("js/overview-model.js"))) is not { } r) return;
        Assert.Equal(["5 h", "2 days", "14 min", "1,193", "…/workspace/autopilot", "/tmp/ws", "1 needs you"], r.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_link_to_a_question_opens_that_question_in_the_Inbox()
    {
        if (_node.RunJson("""
            const env = await import('{ENV}');
            const question = (id, at) => ({ kind: 'question', id, title: 'Question ' + id, createdAt: at, parkReason: null, question: { question: 'Which?', options: ['a', 'b'], recommended: 0 } });
            const items = [question('1', '2026-12-18T10:00:00Z'), question('2', '2026-12-19T10:00:00Z')];
            const e = env.install({ routes: (m, p) => (p.endsWith('/inbox') ? items : p.includes('/inbox/') ? [] : {}) });
            const inbox = await import('{INBOX}');
            const view = e.element('div');
            const stop = await inbox.render({ view, key: 'demo', rest: ['2'] });
            const open = view.querySelectorAll('li.open').map(li => li.getAttribute('data-id'));
            await stop();
            console.log(JSON.stringify(open));
            """.Replace("{ENV}", NodeRunner.TestFile("js/page-env.mjs")).Replace("{INBOX}", NodeRunner.Wwwroot("js/inbox.js"))) is not { } r) return;
        Assert.Equal(["2"], r.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_stylesheet_has_one_column_and_touch_high_buttons_on_a_phone_and_leaves_every_other_page_alone()
    {
        var sheet = CssSheet.Parse(WwwrootFiles.Read("overview.css"));
        Assert.All(sheet.Rules.SelectMany(r => r.Selectors), s => Assert.StartsWith(".ov-page ", s));
        Assert.Equal("minmax(0, 1fr)", sheet.Value(".ov-page .ov-grid", "grid-template-columns", "(max-width: 600px)"));
        Assert.Equal("span 1", sheet.Value(".ov-page .ov-card.big", "grid-column", "(max-width: 600px)"));
        Assert.Equal("var(--h-touch)", sheet.Value(".ov-page .ov-btn", "min-height", "(max-width: 600px)"));
        Assert.Equal("repeat(4, minmax(0, 1fr))", sheet.Value(".ov-page .ov-grid", "grid-template-columns"));
        Assert.Equal("span 2", sheet.Value(".ov-page .ov-card.big", "grid-column"));
        Assert.Equal("0", sheet.Value(".ov-page .ov-card", "min-width"));
        Assert.Empty(sheet.RawColours(".*", includeRgb: true));
        Assert.Equal("44px", System.Text.RegularExpressions.Regex.Match(WwwrootFiles.Read("app.css"), @"--h-touch:\s*(\d+px)").Groups[1].Value);
    }

    [Fact]
    public void The_totals_count_what_waits_and_what_the_running_pools_do_and_skip_unreadable_cards()
    {
        var running = new ProjectOverview("a", "A") { State = ProjectOverviewRules.Running, NeedCount = 5, Pool = new OverviewPool(3, 20, 0, 0, DateTimeOffset.UtcNow) };
        var second = new ProjectOverview("b", "B") { State = ProjectOverviewRules.Running, NeedCount = 2, Pool = new OverviewPool(1, 8, 0, 0, DateTimeOffset.UtcNow) };
        var broken = new ProjectOverview("c", "C") { Error = "no" };
        Assert.Equal(new OverviewTotals(7, 2, 4, 28), ProjectOverviewRules.TotalsOf([running, second, broken]));
    }

    [Fact]
    public async Task The_overview_is_one_read_with_progress_five_questions_as_three_and_one_unreadable_project_on_its_own_card()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        for (var n = 1; n <= 8; n++) tasks.Add("task " + n);
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        foreach (var n in new[] { 1, 2, 3, 4, 5 })
        {
            await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(n)!),
                new TriageResult(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0), CancellationToken.None);
        }

        foreach (var n in new[] { 6, 7, 8 }) tasks.Close(n);

        var (status, body) = await ui.GetAsync("/api/overview");

        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        var demo = Assert.Single(body.GetProperty("projects").EnumerateArray());
        Assert.Equal(3, demo.GetProperty("closed").GetInt32());
        Assert.Equal(8, demo.GetProperty("total").GetInt32());
        Assert.Equal(37, demo.GetProperty("percent").GetInt32());
        Assert.Equal(5, demo.GetProperty("needCount").GetInt32());
        Assert.Equal(3, demo.GetProperty("needs").GetArrayLength());
        Assert.Equal("question", demo.GetProperty("needs")[0].GetProperty("kind").GetString());
        Assert.True(demo.GetProperty("big").GetBoolean());
        Assert.Equal(5, body.GetProperty("totals").GetProperty("need").GetInt32());
    }

    [Fact]
    public async Task One_unreadable_project_shows_its_error_on_its_own_card_and_the_other_still_renders()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.CreateProjectAsync("bad");
        File.WriteAllText(Path.Combine(ui.Workspace.ProjectFolder("bad"), "autopilot.json"), "{ not json");

        var (_, body) = await ui.GetAsync("/api/overview");

        var cards = body.GetProperty("projects").EnumerateArray().ToDictionary(c => c.GetProperty("key").GetString()!);
        Assert.Equal(2, cards.Count);
        Assert.Contains("not valid JSON", cards["bad"].GetProperty("error").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, cards["demo"].GetProperty("error").ValueKind);
        Assert.Equal("No tasks yet", cards["demo"].GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_card_lists_the_stored_schedules_the_scheduler_has_no_job_for_with_the_reinstall_command_and_leaves_off_schedules_out()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo");
        store.Add(new Autopilot.Core.Scheduling.PromptSchedule("tidy", "Tidy", "Tidy up.", "daily", "23:59") { Enabled = true });
        store.Add(new Autopilot.Core.Scheduling.PromptSchedule("cold", "Cold", "Stay off.", "daily", "22:00"));

        var card = await OverviewCardAsync(ui);

        var missing = card.GetProperty("missingSchedules").EnumerateArray().Select(m => m.GetString()).ToList();
        Assert.Equal(["prompt schedule 'tidy' of project demo"], missing);
        Assert.Equal("autopilot schedule reinstall --project demo --yes", card.GetProperty("reinstallCommand").GetString());
    }

    private static async Task<System.Text.Json.JsonElement> OverviewCardAsync(UiFixture ui, string key = "demo")
    {
        var (status, body) = await ui.GetAsync("/api/overview");
        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        return body.GetProperty("projects").EnumerateArray().Single(p => p.GetProperty("key").GetString() == key);
    }

    private static void RunAPool(UiFixture ui)
    {
        ui.AliveProcesses.Add(4242);
        new PoolStateStore(ui.Workspace, "demo").Beat(4242, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Tasks_from_a_tracker_keep_their_task_number_in_the_waiting_count_and_in_the_slots()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var first = tasks.Upsert("github:owner/repo#41", "Lock after five attempts").Task.Number;
        var second = tasks.Upsert("github:owner/repo#42", "Say why it failed").Task.Number;
        var pool = new PoolService(ui.Workspace, "demo");
        pool.Add($"{first}");
        pool.Add($"{second}");
        RunAPool(ui);
        new PoolStateStore(ui.Workspace, "demo").SetSlot($"{first}", "running", null, DateTimeOffset.UtcNow, "checks");

        var card = await OverviewCardAsync(ui);

        var slot = Assert.Single(card.GetProperty("slots").EnumerateArray());
        Assert.Equal(($"{first}", "Lock after five attempts"), (slot.GetProperty("id").GetString(), slot.GetProperty("title").GetString()));
        var (_, status) = await ui.GetAsync("/api/projects/demo/pool/status");
        var counts = status.GetProperty("waitCounts");
        var queued = counts.GetProperty("otherTask").GetInt32() + counts.GetProperty("slot").GetInt32() + counts.GetProperty("pool").GetInt32();
        var numbers = card.GetProperty("pool");
        Assert.Equal((queued, counts.GetProperty("you").GetInt32()), (numbers.GetProperty("waiting").GetInt32(), numbers.GetProperty("onHold").GetInt32()));
        Assert.True(queued + counts.GetProperty("you").GetInt32() > 0);
    }

    [Fact]
    public async Task An_external_id_equal_to_the_number_of_another_task_does_not_break_the_card()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("first");
        tasks.Add("second");
        using (var connection = ui.Workspace.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE tasks SET external_id = '2' WHERE project_key = 'demo' AND number = 1";
            command.ExecuteNonQuery();
        }

        var card = await OverviewCardAsync(ui);

        Assert.Equal(System.Text.Json.JsonValueKind.Null, card.GetProperty("error").ValueKind);
        Assert.Equal(2, card.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_closed_task_with_an_old_parked_record_is_not_counted_and_the_read_leaves_the_record()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var number = tasks.Add("done long ago").Number;
        var state = new PoolStateStore(ui.Workspace, "demo");

        tasks.Close(number);
        state.Park($"{number}", null, "The gate rejected the change.", DateTimeOffset.UtcNow);

        var card = await OverviewCardAsync(ui);

        Assert.Equal(0, card.GetProperty("needCount").GetInt32());
        Assert.Equal(0, card.GetProperty("pool").GetProperty("onHold").GetInt32());
        Assert.Single(state.Parked());
    }

    [Fact]
    public async Task Ready_to_merge_leaves_closed_tasks_out_and_is_the_number_the_Pool_page_lists()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var closed = tasks.Add("merged by hand").Number;
        var open = tasks.Add("waits for its merge").Number;
        var ratings = new Autopilot.Core.PullRequests.ChangeRatingStore(ui.Workspace.ProjectFolder("demo"));
        var rating = new ChangeRatings(new ChangeRating(ChangeRating.High, "wins"), new ChangeRating(ChangeRating.Low, "small"));
        ratings.Set($"{closed}", rating);
        ratings.Set($"{open}", rating);
        tasks.Close(closed);

        var card = await OverviewCardAsync(ui);

        var (_, status) = await ui.GetAsync("/api/projects/demo/pool/status");
        Assert.Equal(1, status.GetProperty("ratings").GetArrayLength());
        Assert.Equal(1, card.GetProperty("pool").GetProperty("readyToMerge").GetInt32());
    }

    [Fact]
    public async Task An_alert_of_the_whole_workspace_is_listed_once_and_on_no_card()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.CreateProjectAsync("other");
        new Autopilot.Core.SelfUpdate.SelfUpdateStore(ui.Workspace.Root, null).SetAlert("The new build does not start.");

        var (_, body) = await ui.GetAsync("/api/overview");

        var alert = Assert.Single(body.GetProperty("alerts").EnumerateArray());
        Assert.Equal(("self-update", System.Text.Json.JsonValueKind.Null), (alert.GetProperty("kind").GetString(), alert.GetProperty("ref").ValueKind));
        Assert.All(body.GetProperty("projects").EnumerateArray(), p => Assert.Equal(0, p.GetProperty("needCount").GetInt32()));
        Assert.Equal(1, body.GetProperty("totals").GetProperty("need").GetInt32());
    }

    [Fact]
    public async Task The_Answer_of_a_card_links_to_that_question()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var number = tasks.Add("task").Number;
        await new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(number)!),
            new TriageResult(TriageLabel.NeedsHuman, "Which? (A) one, (B) two.", [], RiskLevel.Low, ["one", "two"], 0), CancellationToken.None);

        var need = Assert.Single((await OverviewCardAsync(ui)).GetProperty("needs").EnumerateArray());

        Assert.Equal(($"#/p/demo/inbox/{number}", $"#{number}"), (need.GetProperty("href").GetString(), need.GetProperty("ref").GetString()));
    }

    [Fact]
    public void Flaky_tests_are_for_information_and_red_means_red_not_required()
    {
        var at = DateTimeOffset.UtcNow;
        var flaky = new InboxItem(InboxKinds.Flaky, "1", "F", at, null, null);
        Assert.Equal(("info", "For information"), (ProjectOverviewRules.ToneOf(flaky), ProjectOverviewRules.LabelOf(flaky, "info")));
        Assert.Equal("warn", ProjectOverviewRules.ToneOf(new InboxItem(InboxKinds.Parked, "2", "P", at, "An answer is required and preferred", null)));
        Assert.Equal("bad", ProjectOverviewRules.ToneOf(new InboxItem(InboxKinds.Parked, "3", "P", at, "The base is red", null)));
    }
}
