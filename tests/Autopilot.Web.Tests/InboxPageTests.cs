namespace Autopilot.Web.Tests;

/// <summary>
/// #573, the Inbox in the panel look: "Waits for you" (pause, parked tasks, questions, oldest first) and "Answered by
/// the master". The oldest question is open and highlighted; picking an option only selects it and Save saves it.
/// </summary>
public sealed class InboxPageTests
{
    private const string Api = """
        export const calls = [];
        const q = (id, title, text, options, recommended, createdAt) => ({ kind: 'question', id, title, createdAt, parkReason: null,
          question: { id, title, question: text, stale: false, canAnswer: true, options, recommended, inPool: false } });
        let items = [
          { kind: 'paused', id: 'pool', title: 'The pool is paused', createdAt: '2026-11-29T08:00:00Z', parkReason: 'The Claude account hit its usage limit.', question: null, pause: { accountProblem: true, retryAt: null } },
          { kind: 'parked', id: '454', title: 'Harness checks', createdAt: '2026-11-29T09:00:00Z', parkReason: 'It failed 2 times and the retries are used up.', question: null },
          q('297', 'Decisions page', 'Should this ship as one item or be split?', ['Split into three', 'Keep it as one'], 0, '2026-11-29T10:00:00Z'),
          q('321', 'Add-project flow', 'Should this be split?', ['Yes', 'No'], 1, '2026-11-29T11:00:00Z'),
        ];
        const answered = [{ id: 9, workItemId: '524', title: 'Gate rule', kind: 'failure', question: 'The merge gate rejected the change (1 finding).', answer: 'Task problem, not Autopilot', reason: 'r', createdAt: '2026-11-29T15:28:00Z' }];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return answered;
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          if (url.endsWith('/answer-and-continue')) items = items.filter(i => !url.includes('/tasks/' + i.id + '/'));
          if (url.endsWith('/unpark')) items = items.filter(i => !url.includes('/parked/' + i.id + '/'));
          if (url.includes('/decisions/') && url.endsWith('/revert')) answered.length = 0;
          return { triageJob: null, note: null };
        };
        export const put = async () => ({});
        """;

    private const string Setup = """
        const intervals = [];
        globalThis.setInterval = (fn, ms) => { const t = { fn, ms, live: true }; intervals.push(t); return t; };
        globalThis.clearInterval = t => { if (t) t.live = false; };
        globalThis.requestAnimationFrame = f => { f(); return 0; };
        globalThis.document.hidden = false;
        const api = await import('./api.js');
        const inbox = await import('./inbox.js');
        const view = document.createElement('div');
        const stop = await inbox.render({ view, key: 'k' });
        const rows = () => find(view, e => e.tag === 'li' && e.attrs['data-kind']);
        const flush = () => new Promise(r => setTimeout(r, 0));

        """;

    /// <summary>Helpers for the ⋯ menu: the buttons a card shows, its menu items, and a stubbed confirm dialog (task 770).</summary>
    internal const string MenuSetup = """
        const menuItems = row => find(row, e => e.attrs.role === 'menu').flatMap(m => find(m, e => e.tag === 'button'));
        const visible = row => { const inMenu = new Set(menuItems(row)); return find(row, e => e.tag === 'button' && !inMenu.has(e) && !has(e, 'opt')); };
        const dialog = document.createElement('div');
        dialog.showModal = () => {};
        dialog.close = () => {};
        const realGet = document.getElementById;
        document.getElementById = id => (id === 'dialog' ? dialog : realGet(id));
        /** Clicks a menu item; the dialog it opens is answered with yes or no. Returns the dialog title. */
        const choose = async (item, yes) => {
          const pending = item.listeners.click();
          const title = text(find(dialog, e => e.tag === 'h2')[0] ?? { text: '' });
          const buttons = find(dialog, e => e.tag === 'button');
          buttons[yes ? 1 : 0].listeners.click();
          await pending; await flush();
          return title;
        };

        """;

    [Fact]
    public void Shows_both_groups_the_pause_parked_and_questions_with_the_oldest_question_open()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = rows().filter(e => has(e, 'open'));
            const paused = rows().find(e => e.attrs['data-kind'] === 'paused');
            const parked = rows().find(e => e.attrs['data-kind'] === 'parked');
            const result = {
              groups: find(view, e => e.tag === 'section' && e.attrs['data-part']).map(e => e.attrs['data-part']),
              heads: find(view, e => e.tag === 'h3').map(text),
              kinds: rows().map(e => e.attrs['data-kind']),
              open: open.map(e => e.attrs['data-id']),
              openText: text(open[0]),
              options: find(open[0], e => e.attrs['data-option']).length,
              answerButtons: find(view, e => e.tag === 'button' && text(e) === 'Answer').length,
              signIn: find(paused, e => e.tag === 'button' && text(e) === 'Add a sign-in').length,
              parkedText: text(parked),
              live: find(liveSlot, e => e.attrs['data-part'] === 'live').length,
              answered: find(view, e => has(e, 'dec')).map(text),
              stats: find(view, e => has(e, 'inbox-stats')).map(text),
              filter: find(find(view, e => has(e, 'inbox-stats'))[0], e => has(e, 'bt-seg-item')).map(e => e.attrs['aria-pressed']),
            };
            stop();
            console.log(JSON.stringify(result));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(["waits", "answered"], v.GetProperty("groups").EnumerateArray().Select(x => x.GetString()));
        Assert.StartsWith("Waits for you", v.GetProperty("heads")[0].GetString());
        Assert.StartsWith("Answered by the master", v.GetProperty("heads")[1].GetString());
        Assert.Equal(["paused", "parked", "question", "question"], v.GetProperty("kinds").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["297"], v.GetProperty("open").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Should this ship as one item or be split?", v.GetProperty("openText").GetString(), StringComparison.Ordinal);
        Assert.Contains("Recommended", v.GetProperty("openText").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, v.GetProperty("options").GetInt32());
        Assert.Equal(1, v.GetProperty("answerButtons").GetInt32());
        Assert.Equal(1, v.GetProperty("signIn").GetInt32());
        Assert.Contains("It failed 2 times and the retries are used up.", v.GetProperty("parkedText").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, v.GetProperty("live").GetInt32());
        var dec = Assert.Single(v.GetProperty("answered").EnumerateArray()).GetString()!;
        Assert.Contains("#524", dec, StringComparison.Ordinal);
        Assert.Contains("Task problem, not Autopilot", dec, StringComparison.Ordinal);
        Assert.Contains("Undo", dec, StringComparison.Ordinal);
        Assert.Contains("Waitsforyou4", Assert.Single(v.GetProperty("stats").EnumerateArray()).GetString()!.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(["true", "false", "false", "false"], v.GetProperty("filter").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_order_toggle_defaults_to_oldest_first_reverses_the_list_and_is_read_from_storage()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const mem = new Map([['autopilot.inbox.order', 'sideways']]);
            globalThis.localStorage = { getItem: k => mem.has(k) ? mem.get(k) : null, setItem: (k, v) => mem.set(k, String(v)) };
            """ + Setup + """
            const ids = () => rows().map(e => e.attrs['data-id']);
            // the Oldest/Newest switch says the order: no "oldest first" label repeats it in the heading (task 1214)
            const sub = () => find(find(view, e => e.tag === 'section' && e.attrs['data-part'] === 'waits')[0], e => has(e, 'sub')).length;
            const pick = v => find(view, e => e.attrs['data-value'] === v && e.tag === 'button' && e.attrs['aria-pressed'] !== undefined && (e.attrs['data-value'] === 'oldest' || e.attrs['data-value'] === 'newest'))[0].listeners.click();
            const out = { unknown: ids(), subUnknown: sub(), openUnknown: rows().filter(e => has(e, 'open')).map(e => e.attrs['data-id']) };
            pick('newest'); await flush();
            out.newest = ids(); out.subNewest = sub(); out.stored = mem.get('autopilot.inbox.order');
            out.openNewest = rows().filter(e => has(e, 'open')).map(e => e.attrs['data-id']);
            out.ages = rows().every(e => find(e, x => has(x, 'age')).length > 0);
            stop();
            const v2 = document.createElement('div');
            const again = await inbox.render({ view: v2, key: 'k' });
            out.reloaded = find(v2, e => e.tag === 'li' && e.attrs['data-kind']).map(e => e.attrs['data-id']);
            again();
            console.log(JSON.stringify(out));
            """, Api);
        if (r is not { } v) return;
        string[] ids(string n) => [.. v.GetProperty(n).EnumerateArray().Select(x => x.GetString()!)];
        Assert.Equal(["pool", "454", "297", "321"], ids("unknown"));
        Assert.Equal(0, v.GetProperty("subUnknown").GetInt32());
        Assert.Equal(["321", "297", "454", "pool"], ids("newest"));
        Assert.Equal(0, v.GetProperty("subNewest").GetInt32());
        Assert.Equal("newest", v.GetProperty("stored").GetString());
        Assert.Equal(["321", "297", "454", "pool"], ids("reloaded"));
        Assert.Equal(ids("openUnknown"), ids("openNewest"));
        Assert.True(v.GetProperty("ages").GetBoolean());
    }

    [Fact]
    public void Picking_an_option_only_selects_it_Save_saves_it_and_the_answered_question_leaves()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = () => rows().find(e => has(e, 'open'));
            find(open(), e => e.attrs['data-option'] === 'B')[0].listeners.click();
            const postsAfterPick = api.calls.filter(c => c.method === 'POST').length;
            const pressed = find(open(), e => e.attrs['data-option']).map(e => e.attrs['aria-pressed']);
            await find(open(), e => e.tag === 'button' && text(e) === 'Save and continue')[0].listeners.click();
            await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            const after = { ids: rows().map(e => e.attrs['data-id']), open: rows().filter(e => has(e, 'open')).map(e => e.attrs['data-id']) };
            stop();
            console.log(JSON.stringify({ postsAfterPick, pressed, posts, after }));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("postsAfterPick").GetInt32());
        Assert.Equal(["false", "true"], v.GetProperty("pressed").EnumerateArray().Select(x => x.GetString()));
        var post = Assert.Single(v.GetProperty("posts").EnumerateArray());
        Assert.Equal("/projects/k/tasks/297/answer-and-continue", post.GetProperty("url").GetString());
        Assert.Equal("Option B: Keep it as one", post.GetProperty("body").GetProperty("text").GetString());
        Assert.Equal(["pool", "454", "321"], v.GetProperty("after").GetProperty("ids").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["321"], v.GetProperty("after").GetProperty("open").EnumerateArray().Select(x => x.GetString()));
    }

    private const string AskedAgainApi = """
        export const calls = [];
        let items = [{ kind: 'question', id: '448', title: 'Screenshots', createdAt: '2026-11-29T10:00:00Z', parkReason: null,
          question: { id: '448', title: 'Screenshots', question: 'Close 448 as implemented?', stale: false, canAnswer: true, options: ['Close as implemented', 'Keep it open'], recommended: 0, inPool: true,
            askedAgain: { answer: 'Option A: Close as implemented', answeredAt: '2026-11-29T09:00:00Z' } } }];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [];
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          if (url.endsWith('/close') || url.endsWith('/answer-and-continue')) items = [];
          return { triageJob: null, note: null };
        };
        export const put = async () => ({});
        """;

    [Fact]
    public void A_question_asked_again_shows_the_earlier_answer_Back_to_the_pool_the_edit_link_and_Close_task_ends_it_with_Undo()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + MenuSetup + """
            const card = () => rows().find(e => has(e, 'open'));
            const before = text(card());
            const buttons = visible(card()).map(e => e.attrs['aria-label'] ?? text(e));
            const primary = visible(card()).filter(e => has(e, 'p')).map(text);
            const items = menuItems(card()).map(text);
            const separators = find(card(), e => e.attrs.role === 'separator').length;
            const editEl = find(card(), e => e.attrs['data-action'] === 'edit-task')[0];
            const answerForms = find(card(), e => e.attrs['data-option']).length;
            const close = find(card(), e => e.attrs['data-action'] === 'close-task')[0];
            await close.listeners.click(); await flush();
            const toastText = text(find(document.getElementById('toasts'), e => e.attrs['data-part'] === 'undo-toast').at(-1));
            const posts = api.calls.filter(c => c.method === 'POST');
            const left = rows().length;
            stop();
            console.log(JSON.stringify({ before, buttons, primary, items, separators, edit: editEl.attrs.href, editText: text(editEl), editTag: editEl.tag, editClass: editEl.attrs.class ?? null, answerForms, toastText, posts, left }));
            """, AskedAgainApi);
        if (r is not { } v) return;
        var before = v.GetProperty("before").GetString()!;
        Assert.Contains("Asked again after your answer at", before, StringComparison.Ordinal);
        Assert.Contains("Option A: Close as implemented", before, StringComparison.Ordinal);
        Assert.Equal(["Back to the pool with a note", "More actions for #448", "Re-triage", "Dismiss"], v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Back to the pool with a note"], v.GetProperty("primary").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Close task"], v.GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("separators").GetInt32());
        Assert.Equal(0, v.GetProperty("answerForms").GetInt32());
        Assert.Equal("#/p/k/tasks/448", v.GetProperty("edit").GetString());
        Assert.Equal("Edit the task ✎", v.GetProperty("editText").GetString());
        Assert.Equal("a", v.GetProperty("editTag").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, v.GetProperty("editClass").ValueKind);
        Assert.Contains("Undo", v.GetProperty("toastText").GetString(), StringComparison.Ordinal);
        Assert.Equal("/projects/k/tasks/448/close", Assert.Single(v.GetProperty("posts").EnumerateArray()).GetProperty("url").GetString());
        Assert.Equal(0, v.GetProperty("left").GetInt32());
    }

    private const string ParkedApi = """
        export const calls = [];
        let items = ['10', '11', '12', '13'].map(id => ({ kind: 'parked', id, title: 'Task ' + id, createdAt: '2026-11-29T09:00:00Z',
          parkReason: 'The merge gate rejected the change (1 finding(s)):\n- [evidence.review] x\nThe reviewer asked for:\n- Add a test for X', leftover: 'Add a test for X', question: null, approval: id === '10' ? 'code: 1 person needed. A person still merges.' : null,
          ratings: id === '10' ? { win: { level: 'high', reason: 'Hot path.' }, shippingRisk: { level: 'medium', reason: 'Touches data.' } } : undefined,
          assertionChanges: id === '12' ? [{ file: 'tests/OldTests.cs', old: 'Assert.Equal(3, X);', new: 'Assert.Equal(4, ' + 'SomeVeryLongExpectedValueName'.repeat(8) + ');' }] : undefined }));
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [];
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          const m = /\/parked\/(\d+)\//.exec(url);
          if (m) items = items.filter(i => i.id !== m[1]);
          return {};
        };
        export const put = async () => ({});
        """;

    private const string MasterApi = """
        export const calls = [];
        const master = (answers, stopped) => ({ answers, stopped, lastAnswer: 'Keep it parked.', lastAnswerAt: '2026-12-02T18:47:00Z',
          why: 'After the answer triage still says needs-human: A person already decided.', personMust: 'Decide: Should it stay parked? Then answer it, close the task, or take it yourself.' });
        const q = (id, createdAt, m) => ({ kind: 'question', id, title: 'Task ' + id, createdAt, parkReason: 'Parked.', master: m,
          question: { id, title: 'Task ' + id, question: 'Should it stay parked?', stale: false, canAnswer: true, options: ['Yes', 'No'], recommended: 0, inPool: false } });
        const items = [
          q('22', '2026-12-02T08:00:00Z', master(2, true)),
          q('18', '2026-12-02T09:00:00Z', master(1, false)),
          { kind: 'parked', id: '473', title: 'Task 473', createdAt: '2026-12-02T10:00:00Z', parkReason: 'Still not ready.', leftover: 'Still not ready.', question: null, master: master(3, true) },
          { kind: 'parked', id: '590', title: 'Task 590', createdAt: '2026-12-02T11:00:00Z', parkReason: 'Retries are used up.', leftover: 'Retries are used up.', question: null, master: null },
        ];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [];
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    [Fact]
    public void An_item_the_master_answered_shows_a_chip_a_why_line_and_in_the_open_question_the_full_diagnosis()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const part = (id, name) => find(row(id), e => e.attrs['data-part'] === name);
            const chip = id => part(id, 'master-chip').map(text)[0] ?? null;
            const diag = id => part(id, 'master-diag');
            const result = {
              chips: ['22', '18', '473', '590'].map(chip),
              open: has(row('22'), 'open'),
              openBox: diag('22').map(e => find(e, x => x.tag === 'p').map(text)).flat(),
              closedLine: diag('18').map(text),
              parkedLine: diag('473').map(text),
              none: diag('590').length,
            };
            stop();
            console.log(JSON.stringify(result));
            """, MasterApi);
        if (r is not { } v) return;
        Assert.Equal(["Master ×2, stopped", "Master ×1", "Master ×3, stopped", null], v.GetProperty("chips").EnumerateArray().Select(x => x.ValueKind == System.Text.Json.JsonValueKind.Null ? null : x.GetString()));
        Assert.True(v.GetProperty("open").GetBoolean());
        var box = v.GetProperty("openBox").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal(3, box.Count);
        Assert.StartsWith("The master answered 2 times and stopped", box[0], StringComparison.Ordinal);
        Assert.EndsWith(": Keep it parked.", box[0], StringComparison.Ordinal);
        Assert.Equal("Why it is still here: After the answer triage still says needs-human: A person already decided.", box[1]);
        Assert.StartsWith("You: Decide: Should it stay parked?", box[2], StringComparison.Ordinal);
        Assert.Equal("After the answer triage still says needs-human: A person already decided. · You: Decide: Should it stay parked? Then answer it, close the task, or take it yourself.",
            Assert.Single(v.GetProperty("closedLine").EnumerateArray()).GetString());
        Assert.Single(v.GetProperty("parkedLine").EnumerateArray());
        Assert.Equal(0, v.GetProperty("none").GetInt32());
    }

    [Fact]
    public void A_parked_card_shows_the_leftover_and_each_ending_removes_it_Retry_sends_the_note_closes_have_Undo()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + MenuSetup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const act = (id, name) => find(row(id), e => e.attrs['data-action'] === name)[0];
            const buttons = visible(row('10')).map(text);
            const items = menuItems(row('10')).map(text);
            const closeClasses = menuItems(row('10')).map(e => e.attrs.class ?? null);
            const separators = find(row('10'), e => e.attrs.role === 'separator').length;
            const leftover = text(find(row('10'), e => e.attrs['data-part'] === 'leftover')[0]);
            const approval = find(row('10'), e => e.attrs['data-part'] === 'approval').map(text);
            const noApproval = find(row('11'), e => e.attrs['data-part'] === 'approval').length;
            const ratingTexts = { win: find(row('10'), e => e.attrs['data-part'] === 'ratings-win').map(text), risk: find(row('10'), e => e.attrs['data-part'] === 'ratings-risk').map(text), none: find(row('11'), e => e.attrs['data-part'] === 'ratings-win').length };
            const pipelineLink = find(row('10'), e => e.tag === 'a' && text(e) === 'Open in Pipeline').length;
            const approve = id => find(row(id), e => e.attrs['data-action'] === 'approve-assertions').map(text);
            const approveButtons = { held: approve('12'), none: approve('10') };
            const changes = find(row('12'), e => e.attrs['data-part'] === 'assertion-changes').map(text);
            const changeList = find(row('12'), e => e.attrs['data-part'] === 'assertion-changes')[0];
            const changeClasses = [...changeList.set];
            const changeCode = find(changeList, e => e.tag === 'code').map(text);
            // task 1214: one plain sentence, one blue button, code only under a closed "Details", and no note field until "Send back with a note" is clicked
            const noteBefore = find(row('10'), e => e.attrs['data-part'] === 'retry-note').length;
            const details = find(row('12'), e => e.tag === 'details');
            const detailsInfo = details.map(e => ({ open: e.attrs.open ?? null, summary: text(find(e, x => x.tag === 'summary')[0]) }));
            const codeOutsideDetails = find(row('12'), e => e.tag === 'code').filter(c => !details.some(d => find(d, x => x === c).length)).length;
            const sentence = text(find(row('12'), e => e.attrs['data-part'] === 'decide')[0]);
            const primaries = visible(row('12')).filter(e => has(e, 'p')).map(text);
            await act('10', 'retry-with-note').listeners.click();
            await flush();
            const noteAfterClick = find(row('10'), e => e.attrs['data-part'] === 'retry-note').length;
            const withoutNote = api.calls.filter(c => c.method === 'POST').length;
            find(row('10'), e => e.attrs['data-part'] === 'retry-note')[0].value = 'Use the new helper.';
            await act('10', 'retry-with-note').listeners.click();
            await flush();
            await act('11', 'close-done').listeners.click(); await flush();
            await act('12', 'close-not-needed').listeners.click(); await flush();
            const undos = find(document.getElementById('toasts'), e => e.attrs['data-part'] === 'undo-toast').length;
            await act('13', 'take-it').listeners.click();
            await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            const left = rows().length;
            stop();
            console.log(JSON.stringify({ buttons, items, closeClasses, separators, undos, leftover, approval, noApproval, ratingTexts, pipelineLink, approveButtons, changes, changeClasses, changeCode, withoutNote, posts, left, noteBefore, noteAfterClick, detailsInfo, codeOutsideDetails, sentence, primaries }));
            """, ParkedApi);
        if (r is not { } v) return;
        Assert.Equal(["Take it myself", "Send back with a note", "⋯"], v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Close as done", "Close (not needed)"], v.GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["close", "close"], v.GetProperty("closeClasses").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("separators").GetInt32());
        Assert.Equal(2, v.GetProperty("undos").GetInt32());
        Assert.Equal("Add a test for X", v.GetProperty("leftover").GetString());
        Assert.Equal(["Approval: code: 1 person needed. A person still merges."], v.GetProperty("approval").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("noApproval").GetInt32());
        var rated = v.GetProperty("ratingTexts");
        Assert.Equal(["Win high: Hot path."], rated.GetProperty("win").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Shipping risk medium: Touches data."], rated.GetProperty("risk").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, rated.GetProperty("none").GetInt32());
        Assert.Equal(1, v.GetProperty("pipelineLink").GetInt32());
        Assert.Equal(["Approve these assertion changes"], v.GetProperty("approveButtons").GetProperty("held").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(v.GetProperty("approveButtons").GetProperty("none").EnumerateArray());
        Assert.Contains("tests/OldTests.cs", Assert.Single(v.GetProperty("changes").EnumerateArray()).GetString(), StringComparison.Ordinal);
        // the long new assertion is whole in the DOM and the list wraps it instead of cutting it, at 1024 and at 390 px
        Assert.Contains("wrap", v.GetProperty("changeClasses").EnumerateArray().Select(x => x.GetString()));
        var code = v.GetProperty("changeCode").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(2, code.Length);
        Assert.Equal(8 * "SomeVeryLongExpectedValueName".Length + "Assert.Equal(4, );".Length, code[1].Length);
        var css = CssSheet.Load();
        Assert.Equal("normal", css.Value(".inbox .w-why.wrap", "white-space"));
        Assert.Equal("visible", css.Value(".inbox .w-why.wrap", "overflow"));
        Assert.Equal("block", css.Value(".inbox ul.w-why[data-part=\"assertion-changes\"] code", "display"));
        Assert.Equal("pre-wrap", css.Value(".inbox ul.w-why[data-part=\"assertion-changes\"] code", "white-space"));
        Assert.Equal("normal", css.Value(".inbox .w-why", "white-space", "(max-width: 640px)"));
        Assert.Equal(0, v.GetProperty("noteBefore").GetInt32());
        Assert.Equal(1, v.GetProperty("noteAfterClick").GetInt32());
        var detailInfo = Assert.Single(v.GetProperty("detailsInfo").EnumerateArray());
        Assert.Equal("Details", detailInfo.GetProperty("summary").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, detailInfo.GetProperty("open").ValueKind);
        Assert.Equal(0, v.GetProperty("codeOutsideDetails").GetInt32());
        Assert.StartsWith("The gate held #12 because it edits existing assertions.", v.GetProperty("sentence").GetString(), StringComparison.Ordinal);
        Assert.Equal(["Send back with a note"], v.GetProperty("primaries").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("withoutNote").GetInt32());
        var posts = v.GetProperty("posts").EnumerateArray().ToList();
        Assert.Equal(
            ["/projects/k/pool/parked/10/retry", "/projects/k/pool/parked/11/close-done", "/projects/k/pool/parked/12/close-not-needed", "/projects/k/pool/parked/13/take"],
            posts.Select(p => p.GetProperty("url").GetString()));
        Assert.Equal("Use the new helper.", posts[0].GetProperty("body").GetProperty("text").GetString());
        Assert.Equal(0, v.GetProperty("left").GetInt32());
    }

    private const string GroupApi = """
        export const calls = [];
        const change = (file, o, n) => [{ file, old: o, new: n }];
        const same = change('tests/PoolResourceGateTests.cs', 'Assert.Equal(2, x);', 'Assert.Equal(3, x);');
        const parked = (id, changes, reason) => ({ kind: 'parked', id, title: 'Task ' + id, createdAt: '2026-11-29T0' + (id % 10) + ':00:00Z', parkReason: reason, leftover: reason, question: null, assertionChanges: changes });
        let items = [
          parked('20', same, 'The gate held the change.'),
          parked('21', same, 'The gate held the change.'),
          parked('22', change('tests/OtherTests.cs', 'A', 'B'), 'The gate held the change.'),
          parked('23', undefined, 'The research run failed: no worktree.'),
          { kind: 'question', id: '24', title: 'Task 24', createdAt: '2026-11-29T04:00:00Z', parkReason: null,
            masterReview: { outcome: 'left-to-you', reason: 'The pool master left it to a person', at: '2026-11-29T05:00:00Z' },
            question: { id: '24', title: 'Task 24', question: 'Which one?\nSee ADR 0028 and `Foo.Bar`.', stale: false, canAnswer: true, options: ['A', 'B'], recommended: 1, reason: 'it is the smaller change.', inPool: false } },
          { kind: 'base-red', id: 'base', title: 'The base is red', createdAt: '2026-11-29T01:00:00Z', parkReason: 'Failing: Autopilot.Web.Tests.InboxPageTests.X', question: null },
          { kind: 'schedule', id: 's1', title: 'Schedule Daily stopped: out of time', createdAt: '2026-11-29T02:00:00Z', parkReason: 'Schedule Daily stopped: out of time', question: null },
        ];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [];
          if (url.includes('/inbox/master-weekly')) return [{ week: '2026-12-21', answered: 14, left: { security: 2 } }, { week: '2026-12-14', answered: 9, left: {} }];
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          const m = /\/parked\/(\d+)\//.exec(url);
          if (m) items = items.filter(i => i.id !== m[1]);
          return {};
        };
        export const put = async () => ({});
        """;

    [Fact]
    public void Waiting_cards_are_amber_and_failures_red_same_check_cards_are_grouped_and_repeated_texts_and_old_weeks_are_hidden()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const tone = id => ({ ring: has(find(row(id), e => has(e, 'ring'))[0], 'q') ? 'amber' : 'red', age: has(find(row(id), e => has(e, 'age'))[0], 'amber') ? 'amber' : 'red',
              chip: find(row(id), e => has(e, 'kind'))[0].className });
            const groups = find(view, e => e.attrs['data-part'] === 'group');
            const approve = id => find(row(id), e => e.attrs['data-action'] === 'approve-assertions');
            const inGroup = id => groups.some(g => find(g, e => e === row(id)).length > 0);
            const weekly = () => find(view, e => e.attrs['data-part'] === 'weekly').map(text);
            const more = () => find(view, e => e.attrs['data-action'] === 'weekly-more')[0];
            const out = {
              tones: { parked: tone('20'), research: tone('23'), question: tone('24'), base: tone('base'), schedule: tone('s1') },
              groups: groups.length, heading: text(find(groups[0], e => e.attrs['data-part'] === 'group-head')[0]),
              members: ['20', '21', '22'].map(inGroup), approveCounts: ['20', '21', '22'].map(id => approve(id).length),
              groupCode: find(groups[0], e => e.tag === 'code').length, rowCode: find(row('20'), e => e.tag === 'code').length + find(row('21'), e => e.tag === 'code').length,
              masterLeft: text(find(row('24'), e => e.attrs['data-part'] === 'master-review')[0]),
              question: text(find(row('24'), e => e.attrs['data-part'] === 'decide')[0]),
              scheduleBody: find(row('s1'), e => has(e, 'w-why')).length,
              weeklyBefore: weekly(), moreLabel: text(more()),
              baseSaid: text(find(row('base'), e => e.attrs['data-part'] === 'decide')[0]),
              baseDetails: find(row('base'), e => e.tag === 'details').map(d => ({ open: !!d.attrs.open, names: text(d).includes('Autopilot.Web.Tests.InboxPageTests') })),
            };
            more().listeners.click();
            out.weeklyAfter = weekly(); out.lessLabel = text(more());
            await approve('21')[0].listeners.click(); await flush();
            out.posts = api.calls.filter(c => c.method === 'POST').map(c => c.url);
            out.groupsAfter = find(view, e => e.attrs['data-part'] === 'group').length;
            out.left = rows().map(e => e.attrs['data-id']);
            stop();
            console.log(JSON.stringify(out));
            """, GroupApi);
        if (r is not { } v) return;
        var tones = v.GetProperty("tones");
        foreach (var amber in new[] { "parked", "question" })
        {
            Assert.Equal("amber", tones.GetProperty(amber).GetProperty("ring").GetString());
            Assert.Equal("amber", tones.GetProperty(amber).GetProperty("age").GetString());
            Assert.Equal("kind q", tones.GetProperty(amber).GetProperty("chip").GetString());
        }
        foreach (var red in new[] { "research", "base", "schedule" })
        {
            Assert.Equal("red", tones.GetProperty(red).GetProperty("ring").GetString());
            Assert.Equal("red", tones.GetProperty(red).GetProperty("age").GetString());
            Assert.Equal("kind act", tones.GetProperty(red).GetProperty("chip").GetString());
        }
        Assert.Equal(1, v.GetProperty("groups").GetInt32());
        Assert.Equal("2 tasks changed the same check in PoolResourceGateTests", v.GetProperty("heading").GetString());
        Assert.Equal([true, true, false], v.GetProperty("members").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Equal([1, 1, 1], v.GetProperty("approveCounts").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(2, v.GetProperty("groupCode").GetInt32()); // the old and new text, once for the group
        Assert.Equal(0, v.GetProperty("rowCode").GetInt32());
        Assert.Equal("The master left this to you.", v.GetProperty("masterLeft").GetString());
        var sentence = v.GetProperty("question").GetString()!;
        Assert.Equal("Which one? Recommended: B (it is the smaller change).", sentence);
        Assert.Equal(0, v.GetProperty("scheduleBody").GetInt32());
        Assert.DoesNotContain("InboxPageTests", v.GetProperty("baseSaid").GetString());
        var baseDetails = v.GetProperty("baseDetails").EnumerateArray().ToList();
        Assert.Single(baseDetails);
        Assert.False(baseDetails[0].GetProperty("open").GetBoolean());
        Assert.True(baseDetails[0].GetProperty("names").GetBoolean());
        Assert.Equal(["Week of 2026-12-21: the master answered 14, left 2 to you (security and the gate 2)"], v.GetProperty("weeklyBefore").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Show more", v.GetProperty("moreLabel").GetString());
        Assert.Equal(2, v.GetProperty("weeklyAfter").GetArrayLength());
        Assert.Equal("Show less", v.GetProperty("lessLabel").GetString());
        // only the task whose button was clicked is approved
        Assert.Equal(["/projects/k/pool/parked/21/approve-assertions"], v.GetProperty("posts").EnumerateArray().Select(x => x.GetString()).Where(u => u!.Contains("/approve-assertions", StringComparison.Ordinal)));
        Assert.Equal(0, v.GetProperty("groupsAfter").GetInt32());
        Assert.Contains("20", v.GetProperty("left").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("21", v.GetProperty("left").EnumerateArray().Select(x => x.GetString()));
    }

    private const string ReasonApi = """
        export const calls = [];
        const long = 'The reviewer found that the `Foo.Bar` helper drops every second record when the input arrives in batches larger than the buffer, so the change cannot ship yet. More text.';
        const parked = (id, parkReason, extra = {}) => ({ kind: 'parked', id, title: 'Task ' + id, createdAt: '2026-11-29T09:00:00Z', parkReason, leftover: parkReason, question: null, ...extra });
        export let items = [
          parked('41', 'The merge gate rejected the `change`. Details follow.'),
          parked('42', long),
          parked('43', 'The research run failed: no worktree.'),
          parked('44', 'It depends on a task that did not finish (task 37 is parked).'),
          parked('45', 'Held.', { assertionChanges: [{ file: 'tests/T.cs', old: 'A', new: 'B' }] }),
        ];
        export const set = v => { items = v; };
        export const get = async url => (url.includes('/inbox/answered') ? [] : url.endsWith('/inbox') ? items : {});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    [Fact]
    public void A_parked_card_starts_with_the_short_reason_cut_at_a_word_end_and_an_opened_Details_stays_open_after_a_refresh()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const say = id => text(find(row(id), e => e.attrs['data-part'] === 'decide')[0]);
            const out = { s: ['41', '42', '43', '44', '45'].map(say),
              chip43: find(row('43'), e => has(e, 'kind'))[0].className, ring43: has(find(row('43'), e => has(e, 'ring'))[0], 'q'),
              full: text(find(row('42'), e => e.attrs['data-part'] === 'leftover')[0]),
              detailsClosed: find(row('42'), e => e.tag === 'details').map(d => !!d.open) };
            const details = find(row('42'), e => e.tag === 'details')[0];
            details.open = true; details.listeners.toggle();
            api.set(api.items.map(i => (i.id === '42' ? { ...i, title: 'Changed title' } : i)));
            for (const t of intervals.filter(x => x.live)) await t.fn();
            await flush();
            const again = find(row('42'), e => e.tag === 'details')[0];
            out.rebuilt = again !== details; out.reopened = !!again.open; out.otherClosed = !!find(row('41'), e => e.tag === 'details')[0].open;
            stop();
            console.log(JSON.stringify(out));
            """, ReasonApi);
        if (r is not { } v) return;
        var s = v.GetProperty("s").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal("#41: The merge gate rejected the change.", s[0]);
        Assert.NotEqual(s[0], s[1]);
        Assert.StartsWith("#42: The reviewer found that the Foo.Bar helper", s[1], StringComparison.Ordinal);
        Assert.EndsWith("…", s[1], StringComparison.Ordinal);
        Assert.DoesNotContain("`", s[1], StringComparison.Ordinal);
        Assert.True(s[1].Length < 170);
        Assert.DoesNotContain(s[1][..^1].Split(' ').Last(), new[] { "recor", "batche", "buffe" }); // the cut is at a word end
        Assert.Equal("#43: The research run failed: no worktree.", s[2]);
        Assert.Contains("kind act", v.GetProperty("chip43").GetString(), StringComparison.Ordinal);
        Assert.Equal("#44: It depends on task #37, which did not finish.", s[3]);
        Assert.StartsWith("The gate held #45 because it edits existing assertions.", s[4], StringComparison.Ordinal);
        Assert.DoesNotContain("is parked and needs your decision", string.Join(' ', s), StringComparison.Ordinal);
        Assert.Contains("`Foo.Bar`", v.GetProperty("full").GetString(), StringComparison.Ordinal);
        Assert.False(v.GetProperty("detailsClosed")[0].GetBoolean());
        Assert.True(v.GetProperty("rebuilt").GetBoolean());
        Assert.True(v.GetProperty("reopened").GetBoolean());
        Assert.False(v.GetProperty("otherClosed").GetBoolean());
    }

    private const string RemovalApi = """
        export const calls = [];
        const removal = (test, testGone) => [{ file: 'tests/T.cs', old: 'Assert.True(x);', new: '', test, testGone }];
        const parked = (id, changes) => ({ kind: 'parked', id, title: 'Task ' + id, createdAt: '2026-11-29T09:00:00Z', parkReason: 'Held.', leftover: 'Held.', question: null, assertionChanges: changes });
        let items = [parked('30', removal('public void A()')), parked('31', removal('public void B()', true)),
          parked('32', [{ file: 'tests/T.cs', old: 'Assert.True(y);', new: 'return; … Assert.True(y);', test: 'public void C()', switchedOff: true }])];
        export const get = async url => (url.includes('/inbox/') ? [] : url.endsWith('/inbox') ? items : {});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    [Fact]
    public void A_removal_card_names_its_test_and_removals_from_different_tests_are_not_one_check()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const lists = find(view, e => e.attrs['data-part'] === 'assertion-changes').map(text);
            const sentences = find(view, e => e.attrs['data-part'] === 'decide').map(text);
            const groups = find(view, e => e.attrs['data-part'] === 'group').length;
            stop();
            console.log(JSON.stringify({ lists, sentences, groups }));
            """, RemovalApi);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("groups").GetInt32());
        var lists = string.Join('\n', v.GetProperty("lists").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("(removed) in public void A()", lists, StringComparison.Ordinal);
        Assert.Contains("in public void B(): this test method no longer exists", lists, StringComparison.Ordinal);
        Assert.Contains("in public void C(): with the added code the assertion may no longer run or fail", lists, StringComparison.Ordinal);
        Assert.Contains("A removed assertion counts as an edit.", v.GetProperty("sentences")[0].GetString(), StringComparison.Ordinal);
    }

    private const string UnidentifiedApi = """
        export const calls = [];
        const removal = (unidentified, extra = {}) => [{ file: 'tests/a.test.js', old: 'expect(x).toBe(1)', new: '', unidentified, ...extra }];
        const parked = (id, changes) => ({ kind: 'parked', id, title: 'Task ' + id, createdAt: '2026-11-29T09:00:00Z', parkReason: 'Held.', leftover: 'Held.', question: null, assertionChanges: changes });
        // 40 and 41 differ only in the mark of the test, 40 and 42 only in the earlier approval: none of them share one list.
        let items = [parked('40', removal('AAAA')), parked('41', removal('BBBB')), parked('42', removal('AAAA', { changedSinceApproval: true })),
          parked('43', removal('CCCC', { testGone: true }))];
        export const get = async url => (url.includes('/inbox/') ? [] : url.endsWith('/inbox') ? items : {});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    [Fact]
    public void A_removal_card_says_that_the_test_was_not_identified_and_cards_that_differ_are_not_one_check()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const lists = find(view, e => e.attrs['data-part'] === 'assertion-changes').map(text);
            const groups = find(view, e => e.attrs['data-part'] === 'group').length;
            stop();
            console.log(JSON.stringify({ lists, groups }));
            """, UnidentifiedApi);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("groups").GetInt32());
        var lists = v.GetProperty("lists").EnumerateArray().Select(x => x.GetString()!).ToList();
        const string Place = "(removed) in a test that was not identified; the approval covers only this state of the file";
        Assert.Equal(4, lists.Count);
        Assert.EndsWith(Place, lists[0], StringComparison.Ordinal);
        Assert.EndsWith(Place, lists[1], StringComparison.Ordinal);
        Assert.EndsWith(Place + " (the file changed since the approval)", lists[2], StringComparison.Ordinal);
        Assert.EndsWith(Place + ": this test method no longer exists", lists[3], StringComparison.Ordinal);
    }

    private const string EveryCardApi = """
        export const calls = [];
        const q = (id, createdAt, extra) => ({ kind: 'question', id, title: 'Task ' + id, createdAt, parkReason: null,
          question: { id, title: 'Task ' + id, question: 'Split it?', stale: false, canAnswer: true, options: ['Yes', 'No'], recommended: 0, inPool: false, ...extra } });
        const done = (id, proven, canAnswer) => ({ kind: 'done', id, title: 'Done ' + id, createdAt: '2026-12-01T09:00:00Z', proven, parkReason: 'Already done.', question: { id, canAnswer, question: 'q', options: [] } });
        const items = [
          { kind: 'paused', id: 'pool', title: 'Paused', createdAt: '2026-12-01T01:00:00Z', parkReason: 'Limit.', question: null, pause: { accountProblem: true, retryAt: null } },
          { kind: 'paused', id: 'pool2', title: 'Paused 2', createdAt: '2026-12-01T01:30:00Z', parkReason: 'Build server.', question: null, pause: { accountProblem: false, retryAt: null } },
          { kind: 'paused', id: 'pool3', title: 'Paused 3', createdAt: '2026-12-01T01:40:00Z', parkReason: 'Limit.', question: null, pause: { accountProblem: false, retryAt: '2999-01-01T00:00:00Z' } },
          { kind: 'self-update', id: 'self-update', title: 'Self-update', createdAt: '2026-12-01T01:50:00Z', parkReason: 'Rolled back.', question: null },
          { kind: 'report', id: '9', title: 'Research', createdAt: '2026-12-01T01:55:00Z', parkReason: 'Report ready: r/9.md', question: null },
          { kind: 'schedule', id: 's1', title: 'Schedule', createdAt: '2026-12-01T02:00:00Z', parkReason: 'Failed', question: null },
          { kind: 'sync', id: 'sync', title: 'Sync', createdAt: '2026-12-01T02:30:00Z', parkReason: 'Failing', question: null },
          { kind: 'parked', id: '1', title: 'Parked', createdAt: '2026-12-01T03:00:00Z', parkReason: 'Used up.', leftover: 'x', question: null },
          done('2', true, true), done('3', false, true), done('4', false, false),
          q('5', '2026-12-01T05:00:00Z', {}), q('6', '2026-12-01T06:00:00Z', {}), q('7', '2026-12-01T07:00:00Z', { options: [] }),
          q('8', '2026-12-01T08:00:00Z', { askedAgain: { answer: 'A', answeredAt: '2026-12-01T07:00:00Z' } }),
        ];
        export const get = async url => (url.includes('/inbox/answered') ? [] : url.endsWith('/inbox') ? items : {});
        export const post = async (url, body) => { calls.push({ method: 'POST', url, body }); return {}; };
        export const put = async () => ({});
        """;

    [Fact]
    public void Each_kind_shows_the_buttons_of_its_mockup_row_with_at_most_one_blue_and_one_outlined()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + MenuSetup + """
            const result = [];
            const open = async id => { const b = find(rows().find(e => e.attrs['data-id'] === id), e => e.tag === 'button' && text(e) === 'Answer')[0]; await b.listeners.click(); };
            for (const [step, target] of [null, '8', '7'].entries()) {
              if (target) await open(target);
              for (const row of rows()) {
              const b = visible(row);
              result.push({ step, id: row.attrs['data-id'], kind: row.attrs['data-kind'], open: has(row, 'open'), primaries: b.filter(e => has(e, 'p')).length,
                outlined: b.filter(e => has(e, 'bt') && !['p', 'i', 'dz', 'quiet'].some(c => has(e, c))).length, chip: text(find(row, e => has(e, 'kind'))[0] ?? { text: '' }),
                nonBt: b.filter(e => !has(e, 'bt')).length, texts: b.map(text), primaryTexts: b.filter(e => has(e, 'p')).map(text), links: find(row, e => e.tag === 'a').map(e => e.attrs.class ?? null), btLinks: find(row, e => e.tag === 'a' && has(e, 'bt')).length });
              }
            }
            stop();
            console.log(JSON.stringify(result));
            """, EveryCardApi);
        if (r is not { } v) return;
        var cards = v.EnumerateArray().ToList();
        Assert.True(cards.Count >= 15);
        foreach (var c in cards)
        {
            var id = c.GetProperty("id").GetString();
            Assert.True(c.GetProperty("primaries").GetInt32() <= 1, $"card {id}: more than one primary");
            Assert.True(c.GetProperty("outlined").GetInt32() <= 1, $"card {id}: more than one outlined button");
            Assert.Equal(0, c.GetProperty("nonBt").GetInt32());
            Assert.Equal(0, c.GetProperty("btLinks").GetInt32());
        }

        string[] At(int step, string id) => cards.Single(c => c.GetProperty("step").GetInt32() == step && c.GetProperty("id").GetString() == id).GetProperty("texts")
            .EnumerateArray().Select(x => x.GetString()!).ToArray();
        string[] Texts(string id) => cards.First(c => c.GetProperty("id").GetString() == id).GetProperty("texts").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["Add a sign-in"], Texts("pool"));
        Assert.Equal(["Resume"], Texts("pool2"));
        Assert.Equal(["Resume now"], Texts("pool3"));
        Assert.Equal(["Dismiss"], Texts("s1"));
        Assert.Equal(["Dismiss", "Open Settings"], Texts("sync"));
        Assert.Equal(["Dismiss", "Read the report"], Texts("9"));
        Assert.Equal(["Later"], Texts("self-update"));
        Assert.Equal(["Take it myself", "Send back with a note", "⋯"], Texts("1"));
        Assert.Equal(["Not done, build it", "Close task"], Texts("2"));
        Assert.Equal(["Close task", "Not done, build it"], Texts("3"));
        Assert.Empty(Texts("4"));
        Assert.Equal(["Answer"], Texts("6"));
        Assert.Equal(["Save and continue", "Only save the answer", "+ Add a note", "⋯", "Re-triage", "Dismiss"], At(0, "5"));
        Assert.Equal(["Answer"], At(0, "8"));
        Assert.Equal(["Back to the pool with a note", "⋯", "Re-triage", "Dismiss"], At(1, "8"));
        Assert.Equal(["Save and continue", "Only save the answer", "+ Write an answer", "⋯", "Re-triage", "Dismiss"], At(2, "7"));
        string Chip(string id) => cards.First(c => c.GetProperty("id").GetString() == id).GetProperty("chip").GetString()!;
        Assert.Equal("Report", Chip("9"));
        Assert.Equal("Update", Chip("self-update"));
        Assert.Equal("Done: proven", Chip("2"));
        string[] Primary(string id) => cards.First(c => c.GetProperty("id").GetString() == id).GetProperty("primaryTexts").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["Close task"], Primary("2"));
        Assert.Equal(["Not done, build it"], Primary("3"));
        Assert.DoesNotContain("Answer", Texts("9"));
        Assert.DoesNotContain("Answer", Texts("self-update"));
    }

    [Fact]
    public void The_menu_opens_on_the_first_item_moves_with_the_arrows_wraps_and_Escape_gives_the_focus_back()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + MenuSetup + """
            Object.getPrototypeOf(view).focus = function () { document.activeElement = this; };
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const btn = id => find(row(id), e => e.tag === 'button' && e.attrs['aria-haspopup'] === 'menu')[0];
            const menu = id => find(row(id), e => e.attrs.role === 'menu')[0];
            const items = id => menuItems(row(id));
            const key = (id, k) => menu(id).listeners.keydown({ key: k, preventDefault: () => {} });
            const out = {};
            out.closedFirst = menu('10').hidden === true;
            btn('10').listeners.click({ detail: 0, stopPropagation: () => {} });
            out.open = { hidden: menu('10').hidden, expanded: btn('10').attrs['aria-expanded'], first: document.activeElement === items('10')[0] };
            key('10', 'ArrowDown'); out.second = document.activeElement === items('10')[1];
            key('10', 'Home');
            key('10', 'End'); out.last = document.activeElement === items('10')[1];
            key('10', 'ArrowDown'); out.wrapped = document.activeElement === items('10')[0];
            key('10', 'ArrowUp'); out.wrappedUp = document.activeElement === items('10')[1];
            key('10', 'Home'); out.home = document.activeElement === items('10')[0];
            btn('11').listeners.click({ detail: 1, stopPropagation: () => {} });
            out.onlyOne = { first: menu('10').hidden, second: menu('11').hidden };
            key('11', 'Escape');
            out.escaped = { hidden: menu('11').hidden, expanded: btn('11').attrs['aria-expanded'], focusBack: document.activeElement === btn('11') };
            btn('11').listeners.keydown({ key: 'ArrowDown', preventDefault: () => {} });
            out.arrowOpens = { hidden: menu('11').hidden, first: document.activeElement === items('11')[0] };
            key('11', 'Tab'); out.tab = menu('11').hidden;
            btn('12').listeners.click({ detail: 1, stopPropagation: () => {} });
            await items('12')[0].listeners.click(); await flush();
            out.chosen = menu('12')?.hidden ?? 'gone';
            stop();
            console.log(JSON.stringify(out));
            """, ParkedApi);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("closedFirst").GetBoolean());
        Assert.False(v.GetProperty("open").GetProperty("hidden").GetBoolean());
        Assert.Equal("true", v.GetProperty("open").GetProperty("expanded").GetString());
        Assert.True(v.GetProperty("open").GetProperty("first").GetBoolean());
        foreach (var name in new[] { "second", "last", "wrapped", "wrappedUp", "home" }) Assert.True(v.GetProperty(name).GetBoolean(), name);
        Assert.True(v.GetProperty("onlyOne").GetProperty("first").GetBoolean());
        Assert.False(v.GetProperty("onlyOne").GetProperty("second").GetBoolean());
        Assert.True(v.GetProperty("escaped").GetProperty("hidden").GetBoolean());
        Assert.Equal("false", v.GetProperty("escaped").GetProperty("expanded").GetString());
        Assert.True(v.GetProperty("escaped").GetProperty("focusBack").GetBoolean());
        Assert.False(v.GetProperty("arrowOpens").GetProperty("hidden").GetBoolean());
        Assert.True(v.GetProperty("arrowOpens").GetProperty("first").GetBoolean());
        Assert.True(v.GetProperty("tab").GetBoolean());
    }

    [Fact]
    public void Inbox_js_has_no_old_button_classes_the_three_navigation_links_are_anchors_and_menu_css_exists()
    {
        var js = File.ReadAllText(WwwrootFiles.FullPath("js/inbox.js"));
        foreach (var word in new[] { "outline", "link", "lnk", "primary", "btn", "sm" })
        {
            Assert.DoesNotMatch($@"class: '([^']* )?{word}( [^']*)?'", js);
        }

        Assert.DoesNotContain("'primary sm'", js, StringComparison.Ordinal);
        Assert.Contains("h('a', { href: pipelineTaskHref(key, item.id) }, 'Open in Pipeline')", js, StringComparison.Ordinal);
        Assert.Contains("h('a', { href: `#/p/${encodeURIComponent(key)}/pool` }, 'Open pool')", js, StringComparison.Ordinal);
        Assert.Contains("h('a', { href: `#/p/${p}/automations` }, 'Open Automations')", js, StringComparison.Ordinal);
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Contains(".inbox .w-menu {", css, StringComparison.Ordinal);
        Assert.Contains(".inbox .w-more { position: relative", css, StringComparison.Ordinal);
        Assert.Contains(".inbox .w-menu button.close { color: var(--red); }", css, StringComparison.Ordinal);
    }

    [Fact]
    public void Back_to_the_pool_with_a_note_needs_the_note_and_then_sends_it_as_the_answer()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const card = () => rows().find(e => has(e, 'open'));
            const back = () => find(card(), e => e.attrs['data-action'] === 'back-with-note')[0];
            await back().listeners.click();
            await flush();
            const withoutNote = api.calls.filter(c => c.method === 'POST').length;
            const note = find(card(), e => e.tag === 'textarea')[0];
            note.value = 'Close it, the screenshots are not needed.';
            await back().listeners.click();
            await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            stop();
            console.log(JSON.stringify({ withoutNote, posts }));
            """, AskedAgainApi);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("withoutNote").GetInt32());
        var post = Assert.Single(v.GetProperty("posts").EnumerateArray());
        Assert.Equal("/projects/k/tasks/448/answer-and-continue", post.GetProperty("url").GetString());
        Assert.Equal("Close it, the screenshots are not needed.", post.GetProperty("body").GetProperty("text").GetString());
    }

    [Fact]
    public void Saving_an_option_that_closes_the_task_says_it_is_closed_with_Undo()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + MenuSetup + """
            const card = () => rows().find(e => has(e, 'open'));
            find(card(), e => e.attrs['data-option'] === 'B')[0].listeners.click();
            await find(card(), e => e.tag === 'button' && text(e) === 'Save and continue')[0].listeners.click();
            await flush();
            const undoTexts = find(document.getElementById('toasts'), e => e.attrs['data-part'] === 'undo-toast').map(text);
            const plain = find(document.getElementById('toasts'), e => e.attrs['data-part'] !== 'undo-toast').map(text);
            stop();
            console.log(JSON.stringify({ toasts: undoTexts, plain }));
            """, Api.Replace("return { triageJob: null, note: null };", "return { inPool: false, triageJob: null, note: null };", StringComparison.Ordinal));
        if (r is not { } v) return;
        var toasts = v.GetProperty("toasts").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains(toasts, t => t!.Contains("Task #297 closed.", StringComparison.Ordinal) && t.Contains("Undo", StringComparison.Ordinal));
        Assert.DoesNotContain(v.GetProperty("plain").EnumerateArray(), x => x.GetString()!.Contains("is in the pool", StringComparison.Ordinal));
    }

    private const string DecSetup = """
        const dialog = document.createElement('div');
        let shown = 0;
        dialog.showModal = () => { shown++; };
        dialog.close = () => {};
        document.getElementById = () => dialog;
        const dec = () => find(view, e => has(e, 'dec'))[0];
        const key = (k, target) => { let prevented = false; dec().listeners.keydown({ key: k, target, preventDefault: () => { prevented = true; } }); return prevented; };
        const state = () => ({ expanded: dec().attrs['aria-expanded'], full: find(dec(), e => has(e, 'dec-full'))[0].hidden === false });

        """;

    [Fact]
    public void An_answer_is_one_collapsed_line_with_time_task_question_answer_and_Undo()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + DecSetup + """
            const row = dec();
            const line = find(row, e => has(e, 'dec-line'))[0];
            const result = {
              cells: line.kids.map(k => (k.attrs.class || '') + '|' + text(k)),
              href: find(row, e => e.tag === 'a')[0].attrs.href,
              role: row.attrs.role, tabindex: row.attrs.tabindex, state: state(),
              fullText: text(find(row, e => has(e, 'dec-full'))[0]),
            };
            stop();
            console.log(JSON.stringify(result));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(["t|", "w-id|#524", "a|Task problem, not Autopilot"],
            v.GetProperty("cells").EnumerateArray().Select(x => x.GetString()!).Select((c, i) => i == 0 ? "t|" : c));
        Assert.Contains("524", v.GetProperty("href").GetString(), StringComparison.Ordinal);
        Assert.Equal("button", v.GetProperty("role").GetString());
        Assert.Equal("0", v.GetProperty("tabindex").GetString());
        Assert.Equal("false", v.GetProperty("state").GetProperty("expanded").GetString());
        Assert.False(v.GetProperty("state").GetProperty("full").GetBoolean());
    }

    [Fact]
    public void Click_Enter_and_Space_open_the_full_answer_and_again_close_it_but_a_key_inside_a_control_does_not()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + DecSetup + """
            const steps = [];
            dec().listeners.click({ target: dec() }); steps.push(state());
            dec().listeners.click({ target: dec() }); steps.push(state());
            const enterPrevented = key('Enter', dec()); steps.push(state());
            key(' ', dec()); steps.push(state());
            key('Enter', find(dec(), e => e.tag === 'button')[0]); steps.push(state());
            key('a', dec()); steps.push(state());
            key('Enter', dec());
            const full = text(find(dec(), e => has(e, 'dec-full'))[0]);
            const opened = has(dec(), 'open');
            stop();
            console.log(JSON.stringify({ steps, enterPrevented, full, opened }));
            """, Api);
        if (r is not { } v) return;
        var steps = v.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("expanded").GetString() + "/" + s.GetProperty("full").GetBoolean()).ToArray();
        Assert.Equal(["true/True", "false/False", "true/True", "false/False", "false/False", "false/False"], steps);
        Assert.True(v.GetProperty("enterPrevented").GetBoolean());
        // the opened part holds the question, the reason and Undo; the answer is already whole on the line
        Assert.Contains("The merge gate rejected the change (1 finding).", v.GetProperty("full").GetString(), StringComparison.Ordinal);
        Assert.Contains("Undo", v.GetProperty("full").GetString(), StringComparison.Ordinal);
        Assert.True(v.GetProperty("opened").GetBoolean());
    }

    [Fact]
    public void Undo_asks_first_works_collapsed_and_expanded_and_never_toggles_the_row()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + DecSetup + """
            const undo = () => find(dec(), e => has(e, 'undo'))[0];
            const reverts = () => api.calls.filter(c => c.method === 'POST' && c.url.endsWith('/revert')).length;
            let stopped = 0;
            const ev = { stopPropagation: () => { stopped++; } };
            const click = async (confirmIt) => {
              const pending = undo().listeners.click(ev);
              const buttons = find(dialog, e => e.tag === 'button');
              buttons[confirmIt ? 1 : 0].listeners.click();
              await pending; await flush();
            };
            const out = {};
            await click(false); out.cancelled = reverts();
            dec().listeners.click({ target: dec() });
            out.expandedBefore = state().expanded;
            await click(false); out.cancelledExpanded = reverts(); out.stillExpanded = state().expanded;
            await click(true); out.confirmed = reverts();
            out.rowsLeft = find(view, e => has(e, 'dec')).length;
            out.linkStops = (() => { const a = find(view, e => e.tag === 'a' && has(e, 'w-id'))[0]; return !!a; })();
            out.shown = shown; out.stopped = stopped;
            stop();
            console.log(JSON.stringify(out));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("cancelled").GetInt32());
        Assert.Equal("true", v.GetProperty("expandedBefore").GetString());
        Assert.Equal(0, v.GetProperty("cancelledExpanded").GetInt32());
        Assert.Equal("true", v.GetProperty("stillExpanded").GetString());
        Assert.Equal(1, v.GetProperty("confirmed").GetInt32());
        Assert.Equal(0, v.GetProperty("rowsLeft").GetInt32());
        Assert.Equal(3, v.GetProperty("shown").GetInt32());
        Assert.Equal(3, v.GetProperty("stopped").GetInt32());
    }

    [Fact]
    public void The_answer_row_and_its_Undo_are_44px_high_at_375px_without_horizontal_overflow()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var phone = css[css.IndexOf("@media (max-width: 640px) {\n  .inbox .w-line", StringComparison.Ordinal)..];
        phone = phone[..phone.IndexOf("\n}", StringComparison.Ordinal)];
        Assert.Matches(@"\.inbox \.dec-line \{[^}]*min-height: 44px", phone);
        Assert.Matches(@"\.inbox \.dec \.undo \{[^}]*min-height: 44px[^}]*min-width: 44px", phone);
        Assert.Matches(@"\.inbox \.dec \.a \{[^}]*white-space: normal", css);
        Assert.Matches(@"\.inbox \.dec-line \{[^}]*minmax\(0, 1fr\)", css);
        Assert.Matches(@"\.inbox \.dec-full\[hidden\] \{ display: none", css);
    }

    [Fact]
    public void Answer_opens_another_question_and_the_page_reads_itself_every_10_s()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            await find(view, e => e.tag === 'button' && text(e) === 'Answer')[0].listeners.click();
            const open = rows().filter(e => has(e, 'open')).map(e => e.attrs['data-id']);
            const reads = api.calls.filter(c => c.url.endsWith('/inbox')).length;
            const timer = intervals.find(t => t.live && t.ms === 10000);
            await timer.fn(); await flush();
            const after = api.calls.filter(c => c.url.endsWith('/inbox')).length;
            const keptOpen = rows().filter(e => has(e, 'open')).map(e => e.attrs['data-id']);
            stop();
            console.log(JSON.stringify({ open, timer: !!timer, more: after - reads, keptOpen, stopped: !timer.live }));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(["321"], v.GetProperty("open").EnumerateArray().Select(x => x.GetString()));
        Assert.True(v.GetProperty("timer").GetBoolean());
        Assert.Equal(1, v.GetProperty("more").GetInt32());
        Assert.Equal(["321"], v.GetProperty("keptOpen").EnumerateArray().Select(x => x.GetString()));
        Assert.True(v.GetProperty("stopped").GetBoolean());
    }
    private const string KindsApi = """
        export const calls = [];
        const all = [
          { kind: 'schedule', id: 's1', title: 'Daily review', createdAt: '2026-12-01T01:00:00Z', parkReason: 'Stopped after 8 min', question: null },
          { kind: 'sync', id: 'sync', title: 'Sync', createdAt: '2026-12-01T02:00:00Z', parkReason: 'Failing', question: null },
          { kind: 'parked', id: '30', title: 'Tracker task', createdAt: '2026-12-01T03:00:00Z', parkReason: 'Used up.', leftover: 'x', question: null, trackerUrl: 'https://tracker/30' },
          { kind: 'parked', id: '31', title: 'Local task', createdAt: '2026-12-01T04:00:00Z', parkReason: 'Used up.', leftover: 'x', question: null },
          { kind: 'question', id: '32', title: 'Question', createdAt: '2026-12-01T05:00:00Z', parkReason: null,
            question: { id: '32', title: 'Question', question: 'Split?', stale: false, canAnswer: true, options: ['Yes', 'No'], recommended: 0, inPool: false } },
        ];
        let items = [...all];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [{ id: 1, workItemId: '5', title: 't', kind: 'failure', question: 'q', answer: 'a', reason: 'r', createdAt: '2026-12-01T05:00:00Z' }];
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          const m = /\/inbox\/([^/]+)\/([^/]+)\/(dismiss|restore)$/.exec(url);
          if (m && m[3] === 'dismiss') items = items.filter(i => !(i.kind === m[1] && i.id === m[2]));
          if (m && m[3] === 'restore') items = all.filter(i => items.includes(i) || (i.kind === m[1] && i.id === m[2]));
          if (url.includes('/parked/')) return { retried: false };
          return {};
        };
        export const put = async () => ({});
        """;


    private const string QuestionActionsApi = """
        export const calls = [];
        const q = (id, canAnswer, at) => ({ kind: 'question', id, title: 'Task ' + id, createdAt: at, parkReason: null,
          question: { id, title: 'Task ' + id, question: 'Is it done?', stale: false, canAnswer, options: ['Yes', 'No'], recommended: 0, inPool: false } });
        let items = [q('40', false, '2026-12-01T05:00:00Z'), q('41', true, '2026-12-01T06:00:00Z')];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [];
          if (url.endsWith('/inbox')) return items;
          if (url.includes('/jobs/')) return { job: { id: 'j1', isActive: false, status: 'succeeded' } };
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          const m = /\/inbox\/([^/]+)\/([^/]+)\/dismiss$/.exec(url);
          if (m) items = items.filter(i => i.id !== m[2]);
          if (url.endsWith('/triage')) return { id: 'j1', isActive: true };
          return {};
        };
        export const put = async () => ({});
        """;

    [Fact]
    public void A_question_card_offers_Re_triage_and_Dismiss_in_a_tracker_and_a_local_project_and_says_why_it_cannot_be_answered()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const action = (id, name) => find(row(id), e => e.attrs['data-action'] === name);
            const out = {
              tracker: ['retriage', 'dismiss'].map(n => action('40', n).length),
              reason: find(row('40'), e => e.attrs['data-part'] === 'tracker-reason').map(text),
            };
            await action('40', 'dismiss')[0].listeners.click(); await flush();
            out.after = rows().map(e => e.attrs['data-id']);
            // The other question opens with its Answer button.
            find(row('41'), e => e.tag === 'button' && text(e) === 'Answer')[0]?.listeners.click(); await flush();
            out.local = ['retriage', 'dismiss'].map(n => action('41', n).length);
            await action('41', 'retriage')[0].listeners.click(); await flush();
            out.posts = api.calls.filter(c => c.method === 'POST').map(c => c.url);
            stop();
            console.log(JSON.stringify(out));
            """, QuestionActionsApi);
        if (r is not { } v) return;
        Assert.Equal([1, 1], v.GetProperty("tracker").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([1, 1], v.GetProperty("local").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(["This project uses a tracker: answer it there, or dismiss it here. A comment written here (autopilot task comment) is read by triage as a local answer, but it is not posted to the tracker."], v.GetProperty("reason").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["41"], v.GetProperty("after").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["/projects/k/inbox/question/40/dismiss", "/projects/k/tasks/41/triage"], v.GetProperty("posts").EnumerateArray().Select(x => x.GetString()));
    }
    private const string TrackerLinkApi = """
        export const calls = [];
        const q = (id, canAnswer, trackerUrl, at) => ({ kind: 'question', id, title: 'Task ' + id, createdAt: at, parkReason: null,
          question: { id, title: 'Task ' + id, question: 'Is it done?', stale: false, canAnswer, trackerUrl, options: ['Yes', 'No'], recommended: 0, inPool: false } });
        const items = [q('51', false, 'https://tracker.example/items/51', '2026-12-01T04:00:00Z'), q('52', false, 'https://tracker.example/items/52', '2026-12-01T05:00:00Z'),
          q('53', false, null, '2026-12-01T06:00:00Z'), q('54', true, null, '2026-12-01T07:00:00Z')];
        export const get = async url => (url.includes('/inbox/answered') ? [] : url.endsWith('/inbox') ? items : {});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    [Fact]
    public void A_tracker_question_says_Open_in_tracker_with_a_link_on_the_collapsed_row_and_when_opened()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const links = id => find(row(id), e => e.tag === 'a' && e.attrs['data-action'] === 'open-tracker').map(e => ({ text: text(e), href: e.attrs.href }));
            const buttons = id => find(row(id), e => e.tag === 'button').map(text);
            const out = { opened: links('51'), collapsed: links('52'), collapsedButtons: buttons('52'), noUrl: links('53'), noUrlButtons: buttons('53'), local: buttons('54') };
            stop();
            console.log(JSON.stringify(out));
            """, TrackerLinkApi);
        if (r is not { } v) return;
        foreach (var (part, id) in new[] { ("opened", "51"), ("collapsed", "52") })
        {
            var link = v.GetProperty(part).EnumerateArray().Single();
            Assert.Equal("Open in tracker ↗", link.GetProperty("text").GetString());
            Assert.Equal($"https://tracker.example/items/{id}", link.GetProperty("href").GetString());
        }
        Assert.DoesNotContain("Answer", v.GetProperty("collapsedButtons").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(v.GetProperty("noUrl").EnumerateArray());
        Assert.DoesNotContain("Answer", v.GetProperty("noUrlButtons").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Answer", v.GetProperty("local").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_tracker_question_with_options_lists_them_numbered_and_read_only_when_opened_and_has_no_buttons_to_pick()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const out = { why: find(row('52'), e => has(e, 'w-say')).map(text), openButton: find(row('52'), e => e.attrs['data-action'] === 'open-question').length,
              link: find(row('52'), e => e.attrs['data-action'] === 'open-tracker').length };
            find(row('52'), e => e.attrs['data-action'] === 'open-question')[0].listeners.click(); await flush();
            const list = find(row('52'), e => e.tag === 'ol' && e.attrs['data-part'] === 'tracker-options')[0];
            out.items = find(list, e => e.tag === 'li').map(text);
            out.recommended = find(list, e => has(e, 'rec')).map(text);
            out.pick = find(row('52'), e => e.tag === 'button' && (has(e, 'opt') || e.attrs['data-action'] === 'save-answer')).length;
            out.note = find(row('52'), e => e.attrs['data-part'] === 'tracker-reason').length;
            out.link2 = find(row('52'), e => e.attrs['data-action'] === 'open-tracker').length;
            stop();
            console.log(JSON.stringify(out));
            """, TrackerLinkApi);
        if (r is not { } v) return;
        Assert.EndsWith(" · 2 options", v.GetProperty("why")[0].GetString());
        Assert.Equal(1, v.GetProperty("openButton").GetInt32());
        Assert.Equal(1, v.GetProperty("link").GetInt32());
        Assert.Equal(["1Yes" + "Recommended", "2No"], v.GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Recommended"], v.GetProperty("recommended").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("pick").GetInt32());
        Assert.Equal(1, v.GetProperty("note").GetInt32());
        Assert.Equal(1, v.GetProperty("link2").GetInt32());
    }

    [Fact]
    public void The_counters_filter_the_list_and_Answered_shows_only_the_masters_answers()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const seg = value => find(view, e => has(e, 'bt-seg-item') && e.attrs['data-value'] === value)[0];
            const section = name => find(view, e => e.tag === 'section' && e.attrs['data-part'] === name)[0];
            const ids = () => rows().map(e => e.attrs['data-id']);
            const out = { all: ids() };
            seg('parked').listeners.click();
            out.parked = ids(); out.parkedPressed = seg('parked').attrs['aria-pressed'];
            seg('questions').listeners.click();
            out.questions = ids();
            seg('answered').listeners.click();
            out.answered = { waitsHidden: section('waits').hidden, answeredHidden: section('answered').hidden };
            seg('waits').listeners.click();
            out.back = ids();
            stop();
            console.log(JSON.stringify(out));
            """, KindsApi);
        if (r is not { } v) return;
        Assert.Equal(["s1", "sync", "30", "31", "32"], v.GetProperty("all").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["30", "31"], v.GetProperty("parked").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("true", v.GetProperty("parkedPressed").GetString());
        Assert.Equal(["32"], v.GetProperty("questions").EnumerateArray().Select(x => x.GetString()));
        Assert.True(v.GetProperty("answered").GetProperty("waitsHidden").GetBoolean());
        Assert.False(v.GetProperty("answered").GetProperty("answeredHidden").GetBoolean());
        Assert.Equal(5, v.GetProperty("back").GetArrayLength());
    }

    [Fact]
    public void Dismiss_clears_a_schedule_and_a_sync_item_and_Undo_in_the_toast_brings_it_back()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const dismiss = id => find(row(id), e => e.attrs['data-action'] === 'dismiss')[0];
            const out = { scheduleClass: dismiss('s1').attrs.class, link: find(row('s1'), e => e.tag === 'a').map(text) };
            await dismiss('s1').listeners.click(); await flush();
            await dismiss('sync').listeners.click(); await flush();
            out.after = rows().map(e => e.attrs['data-id']);
            const undos = find(document.getElementById('toasts'), e => e.attrs['data-action'] === 'undo');
            await undos.at(-2).listeners.click(); await flush();
            out.restored = rows().map(e => e.attrs['data-id']);
            out.posts = api.calls.filter(c => c.method === 'POST').map(c => c.url);
            stop();
            console.log(JSON.stringify(out));
            """, KindsApi);
        if (r is not { } v) return;
        Assert.Equal("bt p", v.GetProperty("scheduleClass").GetString()); // the only step of a schedule card is its one blue button
        Assert.Equal(["Open Automations"], v.GetProperty("link").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["30", "31", "32"], v.GetProperty("after").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["s1", "30", "31", "32"], v.GetProperty("restored").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["/projects/k/inbox/schedule/s1/dismiss", "/projects/k/inbox/sync/sync/dismiss", "/projects/k/inbox/schedule/s1/restore"],
            v.GetProperty("posts").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_tracker_task_held_for_assertion_changes_is_approved_on_its_card()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = rows().find(e => e.attrs['data-id'] === '30');
            const buttons = find(row, e => e.tag === 'button');
            const out = { buttons: buttons.map(b => b.attrs['data-action']), decide: text(find(row, e => e.attrs['data-part'] === 'decide')[0]) };
            await buttons.find(b => b.attrs['data-action'] === 'approve-assertions').listeners.click(); await flush();
            out.posts = api.calls.filter(c => c.method === 'POST').map(c => c.url);
            stop();
            console.log(JSON.stringify(out));
            """, KindsApi.Replace("trackerUrl: 'https://tracker/30'", "trackerUrl: 'https://tracker/30', assertionChanges: [{ file: 'tests/T.cs', old: 'A', new: 'B' }]", StringComparison.Ordinal));
        if (r is not { } v) return;
        Assert.Contains("approve-assertions", v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.EndsWith("approve it, or end the task in its tracker.", v.GetProperty("decide").GetString(), StringComparison.Ordinal);
        Assert.Contains(v.GetProperty("posts").EnumerateArray(), x => x.GetString()!.EndsWith("/pool/parked/30/approve-assertions", StringComparison.Ordinal));
    }

    [Fact]
    public void A_tracker_parked_task_links_to_its_tracker_and_an_ending_that_changed_nothing_says_Already_handled()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const shown = [];
            const box = document.getElementById('toasts');
            const out = {
              trackerButtons: find(row('30'), e => e.tag === 'button').length,
              trackerLink: find(row('30'), e => e.attrs['data-action'] === 'open-tracker').map(e => [text(e), e.attrs.href]),
            };
            await find(row('31'), e => e.attrs['data-action'] === 'retry-with-note')[0].listeners.click(); await flush(); // opens the note
            find(row('31'), e => e.attrs['data-part'] === 'retry-note')[0].value = 'Try again.';
            await find(row('31'), e => e.attrs['data-action'] === 'retry-with-note')[0].listeners.click(); await flush();
            out.toast = text(find(box, e => has(e, 'toast')).at(-1));
            stop();
            console.log(JSON.stringify(out));
            """, KindsApi);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("trackerButtons").GetInt32());
        var link = Assert.Single(v.GetProperty("trackerLink").EnumerateArray());
        Assert.Equal("Answer in its tracker ↗", link[0].GetString());
        Assert.Equal("https://tracker/30", link[1].GetString());
        Assert.StartsWith("Already handled", v.GetProperty("toast").GetString(), StringComparison.Ordinal);
    }

    private const string PoolApi = """
        export const calls = [];
        export const server = { items: [], pool: null };
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.endsWith('/pool/status')) { if (!server.pool) throw new Error('No status.'); return server.pool; }
          if (url.includes('/inbox/answered')) return [];
          if (url.endsWith('/inbox')) return server.items;
          return {};
        };
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    [Fact]
    public void Nothing_waits_says_what_the_pool_is_doing_with_a_link_to_the_Pool_page()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const timer = intervals.find(t => t.live && t.ms === 10000);
            const line = () => find(view, e => e.attrs['data-part'] === 'pool-state')[0] ?? null;
            const links = () => find(view, e => e.attrs['data-action'] === 'open-pool').map(e => [e.tag, text(e), e.attrs.href, e.className]);
            const read = async (pool, items = []) => { api.server.pool = pool; api.server.items = items; await timer.fn(); await flush(); };
            const seen = async (pool) => {
              await read(pool);
              return { text: text(line()), dot: find(line(), e => has(e, 'dot')).map(e => e.className), role: line().attrs.role, links: links() };
            };
            const slots = [{ state: 'running' }, { state: 'idle' }];
            const out = {};
            out.first = { text: text(line()), links: links() };
            out.running = await seen({ status: 'Running', slots, queue: [1, 2, 3] });
            const kept = line().kids[0];
            await read({ status: 'Running', slots, queue: [4, 5, 6] });
            out.notRewritten = line().kids[0] === kept;
            out.busy = await seen({ status: 'Stopped', busy: true, slots: [], queue: [] });
            out.empty = await seen({ status: 'Stopped', queue: [] });
            out.one = await seen({ status: 'Stopped', queue: [1] });
            out.two = await seen({ status: 'Stopped', queue: [1, 2] });
            out.paused = await seen({ status: 'Running', pause: {}, queue: [1] });
            out.unknown = await seen(null);
            const waiting = [{ kind: 'sync', id: 'sync', title: 'Sync', createdAt: '2026-12-01T02:00:00Z', parkReason: 'Failing', question: null }];
            await read({ status: 'Stopped', queue: [] }, waiting);
            out.waiting = { line: line() !== null, links: links().filter(l => l[3] === 'bt').length };
            out.filtered = [];
            for (const value of ['parked', 'questions']) {
              find(view, e => has(e, 'bt-seg-item') && e.attrs['data-value'] === value)[0].listeners.click();
              out.filtered.push({ nothingHere: text(view).includes('Nothing here'), line: line() !== null, links: links().length });
            }
            out.heading = (await (async () => { find(view, e => has(e, 'bt-seg-item') && e.attrs['data-value'] === 'waits')[0].listeners.click(); await read(null); return text(find(view, e => has(e, 'empty'))[0]); })());
            stop();
            console.log(JSON.stringify(out));
            """, PoolApi);
        if (r is not { } v) return;
        string Line(string name) => v.GetProperty(name).GetProperty("text").GetString()!.Replace(" ", "", StringComparison.Ordinal);
        string[] Dot(string name) => v.GetProperty(name).GetProperty("dot").EnumerateArray().Select(x => x.GetString()!).ToArray();
        void Says(string name, string expected) => Assert.Equal(expected.Replace(" ", "", StringComparison.Ordinal), Line(name));

        Says("first", "The state of the pool could not be read.");
        Says("running", "The pool is running. 1 task in progress, 3 queued.");
        Says("busy", "The pool is running. 0 tasks in progress, 0 queued.");
        Says("empty", "The pool is idle. Its queue is empty.");
        Says("one", "The pool is idle. 1 task waits in its queue.");
        Says("two", "The pool is idle. 2 tasks wait in its queue.");
        Says("paused", "The pool is paused. Nothing runs until it runs again.");
        Says("unknown", "The state of the pool could not be read.");
        Assert.Equal(["dot now"], Dot("running"));
        Assert.Equal(["dot"], Dot("empty"));
        Assert.Equal(["dot paused"], Dot("paused"));
        Assert.Empty(Dot("unknown"));
        Assert.Equal("status", v.GetProperty("running").GetProperty("role").GetString());
        Assert.True(v.GetProperty("notRewritten").GetBoolean());
        foreach (var name in new[] { "first", "running", "empty", "paused", "unknown" })
        {
            var link = Assert.Single(v.GetProperty(name).GetProperty("links").EnumerateArray());
            Assert.Equal(["a", "Open pool", "#/p/k/pool", "bt"], link.EnumerateArray().Select(x => x.GetString()));
        }

        Assert.False(v.GetProperty("waiting").GetProperty("line").GetBoolean());
        Assert.Equal(0, v.GetProperty("waiting").GetProperty("links").GetInt32());
        var filtered = v.GetProperty("filtered").EnumerateArray().ToList();
        Assert.Equal(2, filtered.Count);
        foreach (var f in filtered)
        {
            Assert.True(f.GetProperty("nothingHere").GetBoolean());
            Assert.False(f.GetProperty("line").GetBoolean());
            Assert.Equal(0, f.GetProperty("links").GetInt32());
        }

        var heading = v.GetProperty("heading").GetString()!;
        Assert.Contains("Nothing waits for you", heading, StringComparison.Ordinal);
        Assert.Contains("Questions for you and tasks the pool parked show up here.", heading, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_save_the_answer_saves_without_continuing()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = () => rows().find(e => has(e, 'open'));
            find(open(), e => e.attrs['data-option'] === 'A')[0].listeners.click();
            await find(open(), e => e.attrs['data-action'] === 'save-only')[0].listeners.click(); await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            stop();
            console.log(JSON.stringify(posts));
            """, Api);
        if (r is not { } v) return;
        var post = Assert.Single(v.EnumerateArray());
        Assert.Equal("/projects/k/tasks/297/answer", post.GetProperty("url").GetString());
        Assert.Equal("Option A: Split into three", post.GetProperty("body").GetProperty("text").GetString());
    }

    private const string TrackerAnswerApi = """
        export const calls = [];
        let items = [{ kind: 'question', id: '60', title: 'Tracker task', createdAt: '2026-12-01T10:00:00Z', parkReason: null,
          question: { id: '60', title: 'Tracker task', question: 'Where does it go?', stale: false, canAnswer: false, trackerAnswer: true, trackerPost: true,
            trackerUrl: 'https://tracker.example/items/60', options: ['Header menu', 'Footer'], recommended: 0, inPool: false } }];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.includes('/inbox/answered')) return [];
          if (url.endsWith('/inbox')) return items;
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          if (url.endsWith('/answer-and-continue')) items = [];
          return { inPool: true, note: null };
        };
        export const put = async () => ({});
        """;

    [Fact]
    public void A_tracker_question_can_be_answered_in_the_Inbox_and_posts_to_the_tracker_only_when_the_box_is_ticked()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = () => rows().find(e => has(e, 'open'));
            const out = { tracker: find(open(), e => e.attrs['data-part'] === 'tracker-reason').length };
            const box = find(open(), e => e.attrs['data-action'] === 'post-to-tracker')[0];
            out.boxes = find(open(), e => e.attrs['data-action'] === 'post-to-tracker').length;
            out.boxOn = !!box.attrs.checked;
            out.command = find(open(), e => e.tag === 'code').map(text);
            out.onlySave = find(open(), e => e.attrs['data-action'] === 'save-only').length;
            find(open(), e => e.attrs['data-option'] === 'B')[0].listeners.click();
            await find(open(), e => e.attrs['data-action'] === 'save-continue')[0].listeners.click(); await flush();
            out.posts = api.calls.filter(c => c.method === 'POST');
            out.left = rows().length;
            stop();
            console.log(JSON.stringify(out));
            """, TrackerAnswerApi);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("tracker").GetInt32());
        Assert.Equal(1, v.GetProperty("boxes").GetInt32());
        Assert.False(v.GetProperty("boxOn").GetBoolean());
        Assert.Equal(["autopilot task answer 60 --option N"], v.GetProperty("command").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("onlySave").GetInt32());
        var post = Assert.Single(v.GetProperty("posts").EnumerateArray());
        Assert.Equal("/projects/k/tasks/60/answer-and-continue", post.GetProperty("url").GetString());
        Assert.Equal("Option B: Footer", post.GetProperty("body").GetProperty("text").GetString());
        Assert.False(post.GetProperty("body").TryGetProperty("postToTracker", out _));
        Assert.Equal(0, v.GetProperty("left").GetInt32());
    }

    [Fact]
    public void Ticking_the_post_box_sends_postToTracker_with_the_answer()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = () => rows().find(e => has(e, 'open'));
            await find(open(), e => e.attrs['data-action'] === 'post-to-tracker')[0].listeners.change({ target: { checked: true } });
            find(open(), e => e.attrs['data-option'] === 'A')[0].listeners.click();
            await find(open(), e => e.attrs['data-action'] === 'save-continue')[0].listeners.click(); await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            stop();
            console.log(JSON.stringify(posts));
            """, TrackerAnswerApi);
        if (r is not { } v) return;
        var body = Assert.Single(v.EnumerateArray()).GetProperty("body");
        Assert.True(body.GetProperty("postToTracker").GetBoolean());
        Assert.Equal("Option A: Header menu", body.GetProperty("text").GetString());
    }

    private const string ReleaseApi = """
        export const calls = [];
        const q = id => ({ kind: 'question', id, title: 'Q' + id, createdAt: '2026-11-29T10:00:00Z', parkReason: null,
          question: { id, title: 'Q' + id, question: 'Why?', stale: false, canAnswer: true, options: ['A', 'B'], recommended: 0, inPool: false } });
        const parked = id => ({ kind: 'parked', id, title: 'P' + id, createdAt: '2026-11-29T09:00:00Z', parkReason: 'x', question: null });
        // The 2.4 release holds q1, q2 and a parked task; q3 belongs to 2.5. With the script's `hideAll` flag it holds nothing.
        globalThis.hideAll = false;
        globalThis.hiddenKinds = ['q3'];
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.endsWith('/releases')) return { releases: [{ name: '2.4', state: 'current', openTasks: 3 }, { name: '2.5', state: 'upcoming', openTasks: 1 }], current: '2.4', withoutRelease: 0 };
          if (url.includes('/inbox/answered')) return [];
          if (url.includes('/inbox/master-review') || url.includes('/inbox/master-weekly') || url.includes('/inbox/signals') || url.includes('/inbox/for-you') || url.includes('/pool/status')) return {};
          if (url.includes('/inbox')) {
            const hidden = globalThis.hiddenKinds.map(q);
            const inRelease = globalThis.hideAll ? [] : [q('q1'), q('q2'), parked('p1')];
            return url.includes('release=') ? inRelease : [...inRelease, ...hidden];
          }
          return {};
        };
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    private const string ReleaseSetup = """
        const mem = new Map();
        globalThis.localStorage = { getItem: k => mem.has(k) ? mem.get(k) : null, setItem: (k, v) => mem.set(k, String(v)) };
        globalThis.setInterval = () => ({}); globalThis.clearInterval = () => {};
        globalThis.requestAnimationFrame = f => { f(); return 0; };
        globalThis.document.hidden = false;
        const api = await import('./api.js');
        const rel = await import('./release.js');
        const inbox = await import('./inbox.js');
        const flush = () => new Promise(r => setTimeout(r, 0));
        const mount = async () => { await rel.loadReleases('k'); const view = document.createElement('div'); const stop = await inbox.render({ view, key: 'k' }); return { view, stop }; };
        const waitsText = view => text(find(view, e => e.tag === 'button' && e.attrs['data-value'] === 'waits')[0]);
        const lineOf = view => find(view, e => e.attrs['data-part'] === 'release-hidden');
        const plainInbox = () => api.calls.filter(c => c.url.endsWith('/inbox'));

        """;

    [Fact]
    public void Task_1196_a_release_that_hides_a_question_says_so_and_Show_all_releases_stores_all_and_draws_it()
    {
        var r = PipelineLiveStepsTests.RunNode(ReleaseSetup + """
            const { view, stop } = await mount();
            const before = { waits: waitsText(view), lines: lineOf(view).map(text), button: find(view, e => e.attrs['data-action'] === 'show-all-releases').length,
              role: lineOf(view)[0]?.attrs.role, title: find(view, e => e.tag === 'button' && e.attrs['data-value'] === 'waits')[0].attrs.title, plain: plainInbox().length };
            await find(view, e => e.attrs['data-action'] === 'show-all-releases')[0].listeners.click();
            await flush();
            const after = { waits: waitsText(view), lines: lineOf(view).length, stored: [...mem.values()], plain: plainInbox().length, selection: rel.releaseChoice('k').selection,
              ids: find(view, e => e.tag === 'li' && e.attrs['data-kind']).map(e => e.attrs['data-id']) };
            stop();
            // Selection "all": no second /inbox request and no line.
            const callsBefore = plainInbox().length;
            const third = await mount();
            const all = { lines: lineOf(third.view).length, waits: waitsText(third.view), extra: plainInbox().length - callsBefore };
            third.stop();
            console.log(JSON.stringify({ before, after, all }));
            """, ReleaseApi);
        if (r is not { } v) return;
        var before = v.GetProperty("before");
        Assert.Contains("3of4", before.GetProperty("waits").GetString()!.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(["Release 2.4 shows 3 of 4. 1 open question waits in another release.Show all releases"], before.GetProperty("lines").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, before.GetProperty("button").GetInt32());
        Assert.Equal("status", before.GetProperty("role").GetString());
        Assert.Equal("3 shown in release 2.4, 4 in all releases", before.GetProperty("title").GetString());
        Assert.Equal(1, before.GetProperty("plain").GetInt32());
        var after = v.GetProperty("after");
        Assert.Equal(0, after.GetProperty("lines").GetInt32());
        Assert.Equal("all", after.GetProperty("selection").GetString());
        Assert.Contains(after.GetProperty("stored").EnumerateArray(), x => x.GetString() == "all");
        Assert.Equal(2, after.GetProperty("plain").GetInt32());
        Assert.Contains("q3", after.GetProperty("ids").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("of", after.GetProperty("waits").GetString()!.Replace("Waits for you", "", StringComparison.Ordinal), StringComparison.Ordinal);
        var all = v.GetProperty("all");
        Assert.Equal(0, all.GetProperty("lines").GetInt32());
        Assert.Equal(1, all.GetProperty("extra").GetInt32());
    }

    [Fact]
    public void Task_1196_an_empty_release_with_hidden_questions_does_not_say_nothing_waits()
    {
        var r = PipelineLiveStepsTests.RunNode(ReleaseSetup + """
            globalThis.hideAll = true; globalThis.hiddenKinds = ['q3', 'q4'];
            const { view, stop } = await mount();
            const empty = find(view, e => e.tag === 'h3' || e.tag === 'h4' || has(e, 'empty')).map(text).join('|');
            const out = { empty, line: lineOf(view).map(text), pool: find(view, e => e.attrs['data-part'] === 'pool-state').length };
            stop();
            console.log(JSON.stringify(out));
            """, ReleaseApi);
        if (r is not { } v) return;
        var empty = v.GetProperty("empty").GetString()!;
        Assert.Contains("Nothing waits for you in release 2.4", empty, StringComparison.Ordinal);
        Assert.Contains("2 open questions wait in other releases.", empty, StringComparison.Ordinal);
        Assert.Contains("Release 2.4 shows 0 of 2.", Assert.Single(v.GetProperty("line").EnumerateArray()).GetString(), StringComparison.Ordinal);
    }
}
