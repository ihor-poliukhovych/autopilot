using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>An already-done task in the Inbox: the evidence, and a person who closes it or has it built (D-067).</summary>
public sealed class InboxDoneTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    private static async Task<PoolStateStore> DoneTaskAsync(UiFixture ui, bool proven)
    {
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("print the version"); // 1
        await new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(1)!),
            new TriageResult(TriageLabel.NeedsHuman, "Already done: the command exists.", ["It prints the version."], RiskLevel.Low, AlreadyDone: true),
            CancellationToken.None);
        var state = new PoolStateStore(ui.Workspace, "demo");
        var parkedAt = DateTimeOffset.UtcNow;
        state.Park("1", null, ParkTexts.AlreadyDonePrefix + ", and every criterion was proven.\nMet: It prints the version.", parkedAt);
        state.SetParkReview("1", ParkReviewState.None with { ReviewedParkedAt = parkedAt, DoneProven = proven });
        return state;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_checked_task_is_a_done_item_and_closing_it_takes_it_away(bool proven)
    {
        await using var ui = new UiFixture();
        var state = await DoneTaskAsync(ui, proven);

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("done", item.GetProperty("kind").GetString());
        Assert.Equal(proven, item.GetProperty("proven").GetBoolean());
        Assert.Contains("Met: It prints the version.", item.GetProperty("parkReason").GetString(), StringComparison.Ordinal);

        await ui.PostAsync("/api/projects/demo/tasks/1/close", new { });
        var (_, after) = await ui.GetAsync(Inbox);

        Assert.Empty(after.EnumerateArray());
        Assert.Empty(state.Parked());
    }

    [Fact]
    public async Task An_answer_that_it_is_not_done_puts_the_task_back_and_forgets_the_check()
    {
        await using var ui = new UiFixture();
        var state = await DoneTaskAsync(ui, true);

        await ui.PostAsync("/api/projects/demo/tasks/1/answer-and-continue", new { text = "This is not done yet." });

        Assert.Empty(state.Parked());
        Assert.Equal(ParkReviewState.None.DoneProven, state.ParkReview("1").DoneProven);
        Assert.Contains(new PoolService(ui.Workspace, "demo").List(), i => i.WorkItemId == "1");
    }

    private const string PageApi = """
        export const calls = [];
        let items = [
          { kind: 'done', id: '335', title: 'Print the version', createdAt: '2026-12-01T09:00:00Z', proven: true,
            parkReason: 'Triage says the work is already done, and every criterion was proven.\nMet: it prints the version.',
            question: { id: '335', canAnswer: true, question: 'q', options: [] } },
          { kind: 'done', id: '77', title: 'In the tracker', createdAt: '2026-12-01T10:00:00Z', proven: false,
            parkReason: 'Triage says the work is already done, but not all of it could be proven.',
            question: { id: '77', canAnswer: false, question: 'q', options: [] } },
        ];
        export const get = async url => url.endsWith('/inbox/answered') ? [] : url.endsWith('/inbox') ? items : {};
        export const post = async (url, body) => {
          calls.push({ url, body });
          items = items.filter(i => !url.includes('/tasks/' + i.id + '/'));
          return { changed: true };
        };
        export const put = async () => ({});
        """;

    [Fact]
    public void The_page_offers_to_close_a_local_task_only_and_shows_the_evidence()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            globalThis.setInterval = () => ({});
            globalThis.clearInterval = () => {};
            globalThis.requestAnimationFrame = f => { f(); return 0; };
            globalThis.document.hidden = false;
            const api = await import('./api.js');
            const inbox = await import('./inbox.js');
            const view = document.createElement('div');
            const stop = await inbox.render({ view, key: 'k' });
            const rows = () => find(view, e => e.tag === 'li' && e.attrs['data-kind']);
            const dialog = document.createElement('div');
            dialog.showModal = () => {};
            dialog.close = () => {};
            document.getElementById = () => dialog;
            const inMenu = row => new Set(find(row, e => e.attrs.role === 'menu').flatMap(m => find(m, e => e.tag === 'button')));
            const buttons = row => find(row, e => e.tag === 'button' && !inMenu(row).has(e)).map(text);
            const result = { texts: rows().map(text), buttons: rows().map(buttons), primary: find(rows()[0], e => e.tag === 'button' && has(e, 'p')).map(text) };
            const close = find(rows()[0], e => e.attrs['data-action'] === 'close-task')[0];
            const wait = () => new Promise(done => setTimeout(done, 0));
            let pending = close.listeners.click();
            find(dialog, e => e.tag === 'button')[0].listeners.click();
            await pending; await wait();
            result.afterCancel = api.calls.length;
            pending = close.listeners.click();
            find(dialog, e => e.tag === 'button')[1].listeners.click();
            await pending; await wait();
            result.posts = api.calls.map(c => c.url);
            result.left = rows().map(e => e.attrs['data-id']);
            stop();
            console.log(JSON.stringify(result));
            """, PageApi);
        if (r is not { } v) return;
        Assert.Contains("Met: it prints the version.", v.GetProperty("texts")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(["Not done, build it", "⋯"], v.GetProperty("buttons")[0].EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Not done, build it"], v.GetProperty("primary").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("afterCancel").GetInt32());
        Assert.Empty(v.GetProperty("buttons")[1].EnumerateArray());
        Assert.Contains("lives in the tracker", v.GetProperty("texts")[1].GetString(), StringComparison.Ordinal);
        Assert.Equal(["/projects/k/tasks/335/close"], v.GetProperty("posts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["77"], v.GetProperty("left").EnumerateArray().Select(x => x.GetString()));
    }
}
