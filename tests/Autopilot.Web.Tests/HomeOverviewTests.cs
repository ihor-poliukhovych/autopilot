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
              pool: pool({ inWork: 2, waiting: 21, onHold: 3, readyToMerge: 0 }), slots: [{ id: '207', title: 'Login: lock after five attempts', step: 'checks', minutes: 0 }] }),
            card('three-of-four', { closed: 3, total: 4, percent: 75, left: 1, pool: pool({ waiting: 1 }), action: 'start', lastRun: '2026-12-20T10:00:00Z' }),
            card('empty', { state: 'No tasks yet' }),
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
        Assert.Contains("not valid JSON", r.GetProperty("error").GetString());
        Assert.Equal(5, r.GetProperty("cards").GetInt32());
        Assert.Equal("5 things wait for you. 1 pool works on 2 tasks, 21 more tasks wait.", r.GetProperty("summary").GetString());
        Assert.Equal(0, r.GetProperty("needsButton").GetInt32());
    }

    [Fact]
    public void The_page_reads_again_by_itself_and_draws_again_only_when_the_answer_changed()
    {
        if (_node.RunJson(Script("""
            const first = by('big');
            await e.tick();
            const same = by('big') === first;
            overview.projects[0].needCount = 6;
            await e.tick();
            await stop();
            console.log(JSON.stringify({ same, redrawn: by('big') !== first, reads: e.count('GET /overview'), live: e.intervals.filter(t => t.live).length }));
            """)) is not { } r) return;
        Assert.True(r.GetProperty("same").GetBoolean());
        Assert.True(r.GetProperty("redrawn").GetBoolean());
        Assert.Equal(3, r.GetProperty("reads").GetInt32());
        Assert.Equal(0, r.GetProperty("live").GetInt32());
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
}
