using System.Net;
using System.Text.Json;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Task 830: the task signals of running pool tasks are Inbox items that can be dismissed and wait for nobody.</summary>
public sealed class InboxSignalTests
{
    private const string Inbox = "/api/projects/demo/inbox";
    private const string Signals = Inbox + "/signals";
    private const string Status = "/api/projects/demo/pool/status";

    private static async Task<UiFixture> ProjectWithRunningTasksAsync(int count = 1)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        for (var i = 1; i <= count; i++)
        {
            tasks.Add("task " + i);
            new PoolService(ui.Workspace, "demo").Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return ui;
    }

    private static void Write(UiFixture ui, string task, string kind, int minutesAgo, string? head = "abc123")
    {
        var signal = new TaskSignal(task, kind, TaskSignalKinds.VerdictOf(kind), head, ["fact of " + kind, "second fact"],
            [$"runs/{task}/gate.json"], DateTimeOffset.UtcNow.AddMinutes(-minutesAgo));
        new PoolRunEventStore(ui.Workspace, "demo").Append("run1", PoolRunEvent.TaskSignal, signal.At, task, signal.ToDetail());
    }

    private static async Task<JsonElement[]> ItemsAsync(UiFixture ui) => [.. (await ui.GetAsync(Signals)).Body.EnumerateArray()];

    private static async Task<HttpStatusCode> DismissAsync(UiFixture ui, string task, string kind, string? head = "abc123") =>
        (await ui.SendAsync(HttpMethod.Post, $"{Signals}/{task}/dismiss", new { kind, head })).Status;

    [Fact]
    public async Task Two_signals_of_one_running_task_are_one_item_the_newest_with_facts_and_evidence_and_in_no_waiting_count()
    {
        await using var ui = await ProjectWithRunningTasksAsync();
        Write(ui, "1", TaskSignalKinds.GateWithoutApprove, 40);
        Write(ui, "1", TaskSignalKinds.BudgetHalf, 5);

        var item = Assert.Single(await ItemsAsync(ui));

        Assert.Equal("signal", item.GetProperty("kind").GetString());
        Assert.Equal("1", item.GetProperty("id").GetString());
        Assert.Equal("Task #1: more than half of the budget is used and no gate passed", item.GetProperty("title").GetString());
        var signal = item.GetProperty("signal");
        Assert.Equal("budget-half", signal.GetProperty("kind").GetString());
        Assert.Equal("warning", signal.GetProperty("verdict").GetString());
        Assert.Equal("abc123", signal.GetProperty("head").GetString());
        Assert.Equal(item.GetProperty("createdAt").GetDateTimeOffset(), signal.GetProperty("at").GetDateTimeOffset());
        Assert.Equal("fact of budget-half", signal.GetProperty("facts")[0].GetString());
        Assert.Equal("runs/1/gate.json", signal.GetProperty("evidence")[0].GetString());
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.Equal(0, (await ui.GetAsync("/api/projects/demo/counts")).Body.GetProperty("inbox").GetInt32());
    }

    [Fact]
    public async Task A_dismissed_signal_stays_away_with_the_older_ones_and_a_newer_signal_with_another_head_brings_the_item_back()
    {
        await using var ui = await ProjectWithRunningTasksAsync();
        Write(ui, "1", TaskSignalKinds.GateWithoutApprove, 40);
        Write(ui, "1", TaskSignalKinds.BudgetHalf, 20);

        Assert.Equal(HttpStatusCode.OK, await DismissAsync(ui, "1", TaskSignalKinds.BudgetHalf));
        Assert.Equal(HttpStatusCode.OK, await DismissAsync(ui, "1", TaskSignalKinds.BudgetHalf));

        Assert.Empty(await ItemsAsync(ui));
        Assert.Equal(0, (await ui.GetAsync(Status)).Body.GetProperty("inboxSignals").GetInt32());

        // The dismissed (task, kind, head) never comes back, however new.
        Write(ui, "1", TaskSignalKinds.BudgetHalf, 3);
        Assert.Empty(await ItemsAsync(ui));

        Write(ui, "1", TaskSignalKinds.BudgetHalf, 1, head: "def456");
        Assert.Equal("def456", Assert.Single(await ItemsAsync(ui)).GetProperty("signal").GetProperty("head").GetString());
    }

    [Fact]
    public async Task A_newer_signal_of_another_kind_on_the_same_head_shows_after_a_dismiss_and_a_signal_without_a_head_can_be_dismissed()
    {
        await using var ui = await ProjectWithRunningTasksAsync();
        Write(ui, "1", TaskSignalKinds.NoCommit, 30, head: null);

        Assert.Equal(HttpStatusCode.OK, await DismissAsync(ui, "1", TaskSignalKinds.NoCommit, head: null));
        Assert.Empty(await ItemsAsync(ui));

        Write(ui, "1", TaskSignalKinds.BudgetHalf, 2, head: null);
        Assert.Equal("budget-half", Assert.Single(await ItemsAsync(ui)).GetProperty("signal").GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("merged")]
    [InlineData("parked")]
    [InlineData("closed")]
    [InlineData("removed")]
    public async Task A_task_that_no_longer_runs_in_the_pool_has_no_signal_item(string how)
    {
        await using var ui = await ProjectWithRunningTasksAsync();
        Write(ui, "1", TaskSignalKinds.SameFinding, 10);
        Assert.Single(await ItemsAsync(ui));

        switch (how)
        {
            case "merged":
                new PoolRunEventStore(ui.Workspace, "demo").Append("run1", PoolRunEvent.TaskMerged, DateTimeOffset.UtcNow, "1", "merged");
                break;
            case "parked":
                new PoolStateStore(ui.Workspace, "demo").Park("1", null, "It failed.", DateTimeOffset.UtcNow);
                break;
            case "closed":
                await ui.PostAsync("/api/projects/demo/tasks/1/close", new { });
                break;
            default:
                new PoolService(ui.Workspace, "demo").Remove("1");
                break;
        }

        Assert.Empty(await ItemsAsync(ui));
        Assert.Equal(0, (await ui.GetAsync(Status)).Body.GetProperty("inboxSignals").GetInt32());
    }

    [Fact]
    public async Task The_pool_status_counts_the_items_one_per_task_and_an_old_signal_is_none()
    {
        await using var ui = await ProjectWithRunningTasksAsync(3);
        Write(ui, "1", TaskSignalKinds.GateWithoutApprove, 40);
        Write(ui, "1", TaskSignalKinds.BudgetHalf, 5);
        Write(ui, "2", TaskSignalKinds.SameFinding, 20);
        Write(ui, "3", TaskSignalKinds.NoCommit, 25 * 60);

        Assert.Equal(["1", "2"], (await ItemsAsync(ui)).Select(i => i.GetProperty("id").GetString()));
        var status = (await ui.GetAsync(Status)).Body;
        Assert.Equal(2, status.GetProperty("inboxSignals").GetInt32());
        Assert.Equal(3, status.GetProperty("taskSignals").GetArrayLength());
    }

    [Fact]
    public async Task A_dismiss_needs_a_valid_task_id_and_a_kind()
    {
        await using var ui = await ProjectWithRunningTasksAsync();

        Assert.Equal(HttpStatusCode.BadRequest, await DismissAsync(ui, "_bad", TaskSignalKinds.NoCommit));
        Assert.Equal(HttpStatusCode.BadRequest, await DismissAsync(ui, "1", " "));
    }

    private sealed class OnePullRequest : ITaskPullRequestSource
    {
        public bool AutoMergeOn { get; set; } = true;

        public string State { get; set; } = "OPEN";

        /// <summary>Also lists an open #8 of the same branch with auto-merge on.</summary>
        public bool Second { get; set; }

        public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct) => Task.FromResult(new TaskPullRequestListing(
            [Pull(7, State, AutoMergeOn), .. Second ? new[] { Pull(8, "OPEN", true) } : []], null));

        private static TaskPullRequest Pull(int number, string state, bool autoMerge) =>
            new("#1 task 1", $"https://github.com/acme/shop/pull/{number}", state, Head: "autopilot/1", HeadSha: "bbbbbbbbbbbb2222", AutoMergeOn: autoMerge);
    }

    // A published task is open and no longer in the pool list; a switch-off that failed must still reach a person (ADR 0289).
    [Fact]
    public async Task A_failed_switch_off_of_auto_merge_of_a_published_task_is_in_the_Inbox_until_it_is_resolved()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("task 1");
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(ui.Workspace.ProjectFolder("demo"));
        store.Set("1", new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on", "aaaaaaaaaaaa1111"));
        var pullRequests = new OnePullRequest();
        var guard = new PoolAutoMergeGuard(tasks, new Autopilot.Core.Runs.RunStore(ui.Workspace, "demo"), new PoolRunEventStore(ui.Workspace, "demo"), store, pullRequests, "main",
            (_, _) => Task.FromResult<string?>("permission denied"));

        // Older than the window of the other signals: it stays as long as auto-merge stays on.
        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddDays(-3));

        var item = Assert.Single(await ItemsAsync(ui));
        Assert.Contains("still on", item.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Contains("permission denied", item.GetProperty("signal").GetProperty("facts")[0].GetString(), StringComparison.Ordinal);
        var status = (await ui.GetAsync(Status)).Body;
        Assert.Equal(1, status.GetProperty("inboxSignals").GetInt32());
        var listed = Assert.Single(status.GetProperty("autoMerge").EnumerateArray());
        Assert.Contains("still ON", listed.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.True(listed.GetProperty("switchOffFailed").GetBoolean());

        pullRequests.AutoMergeOn = false;
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Empty(await ItemsAsync(ui));
        Assert.False(Assert.Single((await ui.GetAsync(Status)).Body.GetProperty("autoMerge").EnumerateArray()).GetProperty("on").GetBoolean());
    }

    // The switch-off failed, GitHub merged the pull request and the pool closed the task: the report must still reach the Inbox.
    [Fact]
    public async Task A_merge_without_a_decision_after_a_failed_switch_off_is_in_the_Inbox_although_the_task_is_closed()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("task 1");
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(ui.Workspace.ProjectFolder("demo"));
        store.Set("1", new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on", "aaaaaaaaaaaa1111"));
        var pullRequests = new OnePullRequest();
        var guard = new PoolAutoMergeGuard(tasks, new Autopilot.Core.Runs.RunStore(ui.Workspace, "demo"), new PoolRunEventStore(ui.Workspace, "demo"), store, pullRequests, "main",
            (_, _) => Task.FromResult<string?>("permission denied"));
        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddMinutes(-10));

        await ui.PostAsync("/api/projects/demo/tasks/1/close", new { });
        pullRequests.State = "MERGED";
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        var item = (await ItemsAsync(ui)).Single(i => i.GetProperty("signal").GetProperty("kind").GetString() == TaskSignalKinds.AutoMergeNotSwitchedOff);
        Assert.Equal("Task #1: switching auto-merge off failed and the pull request is no longer open, check what was merged", item.GetProperty("title").GetString());
        Assert.Equal("1", item.GetProperty("id").GetString());
        Assert.Contains("merged without anyone deciding", item.GetProperty("signal").GetProperty("facts")[0].GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_report_of_a_merged_pull_request_is_seen_beside_the_failed_switch_off_of_the_next_one()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("task 1");
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(ui.Workspace.ProjectFolder("demo"));
        store.Set("1", new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on", "aaaaaaaaaaaa1111"));
        var pullRequests = new OnePullRequest();
        var guard = new PoolAutoMergeGuard(tasks, new Autopilot.Core.Runs.RunStore(ui.Workspace, "demo"), new PoolRunEventStore(ui.Workspace, "demo"), store, pullRequests, "main",
            (_, _) => Task.FromResult<string?>("permission denied"));
        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddMinutes(-10));

        pullRequests.State = "MERGED";
        pullRequests.Second = true;
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal([TaskSignalKinds.AutoMergeNotSwitchedOff, TaskSignalKinds.AutoMergeStillOn],
            (await ItemsAsync(ui)).Select(i => i.GetProperty("signal").GetProperty("kind").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Two_signals_of_one_task_are_drawn_dismissed_and_focused_apart()
    {
        var api = Api
            .Replace("let signals = [signal('104', 'warning', ['first fact', 'second fact']), signal('98', 'problem', ['a finding is open'])];",
                """
                let signals = ['one', 'two'].map((words, i) => ({ ...signal('104', 'warning', [words]), title: `Task #104: ${words}`,
                  signal: { kind: `kind-${i}`, verdict: 'warning', head: 'abc', facts: [words] } }));
                """, StringComparison.Ordinal)
            .Replace("!url.includes(`/signals/${s.id}/`)", "s.signal.kind !== body.kind", StringComparison.Ordinal);
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const drawn = rows();
            const labels = drawn.map(row => button(row).attrs['aria-label']);
            api.setFail(true);
            focused.length = 0;
            const failing = button(rows()[0]).listeners.click();
            const busy = rows().map(row => text(button(row)));
            const untouched = rows()[1] === drawn[1];
            await failing; await flush();
            const failed = [...focused];
            api.setFail(false);
            focused.length = 0;
            const first = rows()[0];
            await button(rows()[1]).listeners.click();
            await flush();
            console.log(JSON.stringify({ labels, busy, untouched, failed, left: rows().map(row => button(row).attrs['aria-label']),
              kept: rows()[0] === first, focused }));
            stop();
            """, api);
        if (r is not { } v) return;
        string[] List(string name) => [.. v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];
        Assert.Equal(["Dismiss the signal of #104: one", "Dismiss the signal of #104: two"], List("labels"));
        Assert.Equal(["Dismissing…", "Dismiss"], List("busy"));
        Assert.True(v.GetProperty("untouched").GetBoolean());
        Assert.Equal(["Dismiss the signal of #104: one"], List("failed"));
        Assert.Equal(["Dismiss the signal of #104"], List("left"));
        Assert.True(v.GetProperty("kept").GetBoolean());
        Assert.Equal(["Dismiss the signal of #104"], List("focused"));
    }

    [Fact]
    public async Task A_closed_task_shows_no_signal_that_auto_merge_was_switched_off()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("task 1");
        new PoolRunEventStore(ui.Workspace, "demo").Append("run1", PoolRunEvent.TaskSignal, DateTimeOffset.UtcNow, "1",
            new TaskSignal("1", TaskSignalKinds.AutoMergeHeadMoved, "warning", "c1", ["switched off"], [], DateTimeOffset.UtcNow).ToDetail());

        await ui.PostAsync("/api/projects/demo/tasks/1/close", new { });

        Assert.Empty(await ItemsAsync(ui));
    }

    private const string Api = """
        export const calls = [];
        export let fail = false;
        export const setFail = v => { fail = v; };
        const signal = (id, verdict, facts) => ({ kind: 'signal', id, title: `Task #${id}: words`, createdAt: new Date(Date.now() - 120000).toISOString(),
          signal: { kind: verdict === 'problem' ? 'same-finding' : 'budget-half', verdict, head: 'abc', facts, evidence: [`runs/${id}/gate.json`] } });
        let signals = [signal('104', 'warning', ['first fact', 'second fact']), signal('98', 'problem', ['a finding is open'])];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.endsWith('/inbox/signals')) return signals;
          if (url.includes('/inbox')) return [];
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          if (fail) throw new Error('The database is busy.');
          signals = signals.filter(s => !url.includes(`/signals/${s.id}/`));
          return { dismissed: true };
        };
        export const put = async () => ({});
        """;

    private const string Setup = """
        globalThis.setInterval = () => ({});
        globalThis.clearInterval = () => {};
        globalThis.requestAnimationFrame = f => { f(); return 0; };
        globalThis.document.hidden = false;
        // The fake DOM has no parents: a removed panel is taken out of whatever holds it.
        const view = document.createElement('div');
        const proto = Object.getPrototypeOf(view);
        proto.remove = function () { for (const holder of find(view, e => e.kids.includes(this))) holder.kids = holder.kids.filter(k => k !== this); };
        const focused = [];
        proto.focus = function () { focused.push(this.attrs['aria-label']); };
        const api = await import('./api.js');
        const inbox = await import('./inbox.js');
        const stop = await inbox.render({ view, key: 'k' });
        const flush = () => new Promise(r => setTimeout(r, 0));
        const panel = () => find(view, e => e.attrs['data-part'] === 'signals')[0] ?? null;
        const rows = () => find(view, e => e.tag === 'li' && e.attrs['data-kind'] === 'signal');
        const button = row => find(row, e => e.attrs['data-action'] === 'dismiss-signal')[0];
        const stats = () => text(find(view, e => has(e, 'inbox-stats'))[0]);

        """;

    [Fact]
    public void The_Inbox_page_draws_the_signals_in_their_own_panel_with_a_chip_per_verdict()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const [warning, problem] = rows();
            console.log(JSON.stringify({
              parts: find(view, e => e.tag === 'section' && e.attrs['data-part']).map(e => e.attrs['data-part']),
              head: text(find(panel(), e => has(e, 'w-head'))[0]),
              chips: rows().map(row => { const chip = find(row, e => has(e, 'kind'))[0]; return text(chip) + ' ' + chip.className; }),
              warningText: text(warning),
              why: text(find(warning, e => has(e, 'w-why'))[0]),
              tips: find(warning, e => has(e, 'w-why') || has(e, 'w-title')).map(e => e.attrs.title),
              href: find(problem, e => e.tag === 'a')[0].attrs.href,
              label: button(warning).attrs['aria-label'],
              stats: stats(),
              hot: find(view, e => has(e, 'hot')).length,
              empty: text(find(view, e => e.attrs['data-part'] === 'waits')[0]),
            }));
            stop();
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(["waits", "signals", "answered"], v.GetProperty("parts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Task signals2newest first", v.GetProperty("head").GetString());
        Assert.Equal(["Warning kind warning", "Problem kind problem"], v.GetProperty("chips").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Open task", v.GetProperty("warningText").GetString(), StringComparison.Ordinal);
        Assert.Equal("first fact", v.GetProperty("why").GetString());
        Assert.All(v.GetProperty("tips").EnumerateArray(), t => Assert.Equal("first fact\nsecond fact\nEvidence: runs/104/gate.json", t.GetString()));
        Assert.Equal(2, v.GetProperty("tips").GetArrayLength());
        Assert.Contains("98", v.GetProperty("href").GetString(), StringComparison.Ordinal);
        Assert.Equal("Dismiss the signal of #104", v.GetProperty("label").GetString());
        Assert.Contains("Signals2", v.GetProperty("stats").GetString(), StringComparison.Ordinal);
        Assert.Contains("Waits for you0", v.GetProperty("stats").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, v.GetProperty("hot").GetInt32());
        Assert.Contains("Nothing waits for you", v.GetProperty("empty").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Dismiss_posts_the_shown_kind_and_head_moves_the_focus_on_and_the_panel_goes_with_the_last_row()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            api.setFail(true);
            await button(rows()[0]).listeners.click();
            await flush();
            const failed = { rows: rows().length, disabled: !!button(rows()[0]).disabled, label: text(button(rows()[0])), toast: text(toasts) };
            api.setFail(false);
            const pending = button(rows()[0]).listeners.click();
            const busy = { text: text(button(rows()[0])), disabled: !!button(rows()[0]).disabled, aria: rows()[0].attrs['aria-busy'], cls: rows()[0].className };
            focused.length = 0;
            await pending; await flush();
            const after = { ids: rows().map(e => e.attrs['data-id']), focused: [...focused], toast: text(toasts) };
            await button(rows()[0]).listeners.click();
            await flush();
            console.log(JSON.stringify({ failed, busy, after, posts: api.calls.filter(c => c.method === 'POST'), panel: panel() !== null, stats: stats() }));
            stop();
            """, Api);
        if (r is not { } v) return;
        var failed = v.GetProperty("failed");
        Assert.Equal(2, failed.GetProperty("rows").GetInt32());
        Assert.False(failed.GetProperty("disabled").GetBoolean());
        Assert.Equal("Dismiss", failed.GetProperty("label").GetString());
        Assert.Contains("The database is busy.", failed.GetProperty("toast").GetString(), StringComparison.Ordinal);
        var busy = v.GetProperty("busy");
        Assert.Equal("Dismissing…", busy.GetProperty("text").GetString());
        Assert.True(busy.GetProperty("disabled").GetBoolean());
        Assert.Equal("true", busy.GetProperty("aria").GetString());
        Assert.Equal("w-row busy", busy.GetProperty("cls").GetString());
        var after = v.GetProperty("after");
        Assert.Equal(["98"], after.GetProperty("ids").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Dismiss the signal of #98"], after.GetProperty("focused").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("The signal of #104 is dismissed.", after.GetProperty("toast").GetString(), StringComparison.Ordinal);
        var post = v.GetProperty("posts")[1];
        Assert.Equal("/projects/k/inbox/signals/104/dismiss", post.GetProperty("url").GetString());
        Assert.Equal("budget-half", post.GetProperty("body").GetProperty("kind").GetString());
        Assert.Equal("abc", post.GetProperty("body").GetProperty("head").GetString());
        Assert.False(v.GetProperty("panel").GetBoolean());
        Assert.DoesNotContain("Signals", v.GetProperty("stats").GetString(), StringComparison.Ordinal);
    }
}
