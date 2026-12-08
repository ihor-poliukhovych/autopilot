namespace Autopilot.Web.Tests;

/// <summary>#843: the Inbox buttons that let the pool master review questions outside the pool, and what they show.</summary>
public sealed class InboxMasterReviewPageTests
{
    private const string Api = """
        export const calls = [];
        const q = (id, title, eligible, extra = {}) => ({ kind: 'question', id, title, createdAt: '2026-12-08T0' + id + ':00:00Z', parkReason: null, masterReviewEligible: eligible, masterReview: null,
          question: { id, title, question: 'Which one?', stale: false, canAnswer: true, options: ['A', 'B'], recommended: 0, inPool: false }, ...extra });
        export const state = {
          items: [q('1', 'First', true), q('2', 'Second', true), q('3', 'Third', false, { masterReview: { outcome: 'left-to-you', reason: 'It is about paid work.', at: '2026-12-08T10:00:00Z' } }),
            q('4', 'Fourth', false, { masterReview: { outcome: 'held', reason: 'waits for the pool master\'s decision window.', at: '2026-12-08T10:00:00Z' } })],
          review: { running: false, done: 0, total: 0, currentId: null, summary: null, masterOn: true },
          answered: [{ id: 9, workItemId: '5', title: 'Fifth', kind: 'answer', question: 'Which one?', answer: 'option 1', reason: 'r', createdAt: '2026-12-08T09:00:00Z', outsidePool: true }],
        };
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return state.answered;
          if (url.endsWith('/inbox/master-review')) return state.review;
          if (url.endsWith('/inbox')) return state.items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          if (url.endsWith('/inbox/master-review')) { state.review = { ...state.review, running: true, total: body ? 1 : 2, done: 0, currentId: '1' }; return { total: body ? 1 : 2 }; }
          return {};
        };
        export const put = async () => ({});
        """;

    private const string Setup = """
        globalThis.setInterval = () => ({});
        globalThis.clearInterval = () => {};
        globalThis.requestAnimationFrame = f => { f(); return 0; };
        globalThis.document.hidden = false;
        const dialog = document.createElement('div');
        dialog.showModal = () => {};
        dialog.close = () => {};
        const realGet = document.getElementById;
        document.getElementById = id => (id === 'dialog' ? dialog : realGet(id));
        const api = await import('./api.js');
        const inbox = await import('./inbox.js');
        const view = document.createElement('div');
        const stop = await inbox.render({ view, key: 'k' });
        const flush = () => new Promise(r => setTimeout(r, 0));
        const bar = () => find(view, e => e.attrs['data-action'] === 'master-review-all')[0];
        const status = () => text(find(view, e => has(e, 'rv-status'))[0]);

        """;

    [Fact]
    public void The_bar_button_counts_the_eligible_questions_and_the_open_question_has_its_own_button()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = find(view, e => e.tag === 'li' && has(e, 'open'))[0];
            const result = {
              label: text(bar()), hidden: !!bar().hidden, disabled: !!bar().disabled, group: find(view, e => has(e, 'inbox-review')).length,
              one: find(open, e => e.attrs['data-action'] === 'master-review-one').map(text),
              oneOnClosed: find(view, e => e.tag === 'li' && !has(e, 'open')).map(li => find(li, e => e.attrs['data-action'] === 'master-review-one').length),
              notes: find(view, e => e.attrs['data-part'] === 'master-review').map(e => `${[...e.set].join(' ')}|${text(e)}`),
              mark: find(view, e => e.attrs['data-part'] === 'outside-pool').map(text),
            };
            stop();
            console.log(JSON.stringify(result));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal("Let the master review (2)", v.GetProperty("label").GetString());
        Assert.False(v.GetProperty("hidden").GetBoolean());
        Assert.False(v.GetProperty("disabled").GetBoolean());
        Assert.Equal(1, v.GetProperty("group").GetInt32());
        Assert.Equal(["Let the master review"], v.GetProperty("one").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([0, 0, 0], v.GetProperty("oneOnClosed").EnumerateArray().Select(x => x.GetInt32()));
        var notes = v.GetProperty("notes").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains(notes, n => n.Contains("mrev", StringComparison.Ordinal) && !n.Contains("held", StringComparison.Ordinal) && n.EndsWith("The master left this to you: It is about paid work.", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("mrev held", StringComparison.Ordinal) && n.Contains("Not reviewed: ", StringComparison.Ordinal));
        Assert.Equal(["outside the pool"], v.GetProperty("mark").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_bar_button_is_hidden_at_zero()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup.Replace("const stop = await", "api.state.items.forEach(i => { i.masterReviewEligible = false; });\nconst stop = await") + """
            const result = { hidden: !!bar().hidden, label: text(bar()) };
            stop();
            console.log(JSON.stringify(result));
            """, Api);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("hidden").GetBoolean());
        Assert.Equal("Let the master review (0)", v.GetProperty("label").GetString());
    }

    [Fact]
    public void A_click_asks_once_with_the_cost_and_starts_the_review_and_cancel_sends_nothing()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const answerDialog = async yes => {
              const pending = bar().listeners.click();
              await flush();
              const title = text(find(dialog, e => e.tag === 'h2')[0]);
              const body = text(dialog);
              find(dialog, e => e.tag === 'button')[yes ? 1 : 0].listeners.click();
              await pending; await flush();
              return { title, body };
            };
            const no = await answerDialog(false);
            const postsAfterCancel = api.calls.filter(c => c.method === 'POST').length;
            const yes = await answerDialog(true);
            const posts = api.calls.filter(c => c.method === 'POST' && c.url.endsWith('/inbox/master-review'));
            const result = { title: no.title, cost: no.body.includes('Up to 4 agent runs'), postsAfterCancel, posts: posts.length, body: posts[0]?.body ?? null,
              status: status(), disabled: !!bar().disabled, tip: bar().attrs.title, rowChip: find(view, e => e.attrs['data-part'] === 'reviewing').map(text) };
            stop();
            console.log(JSON.stringify(result));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal("Let the master review 2 questions?", v.GetProperty("title").GetString());
        Assert.True(v.GetProperty("cost").GetBoolean());
        Assert.Equal(0, v.GetProperty("postsAfterCancel").GetInt32());
        Assert.Equal(1, v.GetProperty("posts").GetInt32());
        Assert.Equal("The master reviews question 1 of 2", v.GetProperty("status").GetString());
        Assert.True(v.GetProperty("disabled").GetBoolean());
        Assert.Equal("The master is reviewing. Wait until it ends.", v.GetProperty("tip").GetString());
        Assert.Equal(["Master reviews"], v.GetProperty("rowChip").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_one_question_button_sends_its_id_without_a_confirm_and_a_master_that_is_off_disables_both()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const one = find(view, e => e.attrs['data-action'] === 'master-review-one')[0];
            await one.listeners.click();
            await flush();
            const sent = api.calls.filter(c => c.method === 'POST' && c.url.endsWith('/inbox/master-review')).map(c => c.body);
            const dialogOpened = find(dialog, e => e.tag === 'h2').length;
            // The master is off in the settings.
            api.state.review = { running: false, done: 0, total: 0, currentId: null, summary: null, masterOn: false };
            await api.get('/projects/k/inbox/master-review');
            stop();
            const view2 = document.createElement('div');
            const stop2 = await inbox.render({ view: view2, key: 'k' });
            const all = find(view2, e => e.attrs['data-action'] === 'master-review-all')[0];
            const single = find(view2, e => e.attrs['data-action'] === 'master-review-one')[0];
            const result = { sent, dialogOpened, allDisabled: !!all.disabled, singleDisabled: !!single.disabled, allTip: all.attrs.title, status: text(find(view2, e => has(e, 'rv-status'))[0]) };
            stop2();
            console.log(JSON.stringify(result));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal("1", v.GetProperty("sent")[0].GetProperty("id").GetString());
        Assert.Equal(0, v.GetProperty("dialogOpened").GetInt32());
        Assert.True(v.GetProperty("allDisabled").GetBoolean());
        Assert.True(v.GetProperty("singleDisabled").GetBoolean());
        Assert.Equal("The pool master is off in the pool settings.", v.GetProperty("allTip").GetString());
        Assert.Equal("The pool master is off in the pool settings.", v.GetProperty("status").GetString());
    }
}
