namespace Autopilot.Web.Tests;

/// <summary>
/// #573, the Inbox in the GoOps look: "Waits for you" (pause, parked tasks, questions, oldest first) and "Answered by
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
              signIn: find(paused, e => e.tag === 'button' && text(e) === 'Sign in again').length,
              parkedText: text(parked),
              live: find(liveSlot, e => e.attrs['data-part'] === 'live').length,
              answered: find(view, e => has(e, 'dec')).map(text),
              stats: find(view, e => has(e, 'inbox-stats')).map(text),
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
    }

    [Fact]
    public void Picking_an_option_only_selects_it_Save_saves_it_and_the_answered_question_leaves()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const open = () => rows().find(e => has(e, 'open'));
            find(open(), e => e.attrs['data-option'] === 'B')[0].listeners.click();
            const postsAfterPick = api.calls.filter(c => c.method === 'POST').length;
            const pressed = find(open(), e => e.attrs['data-option']).map(e => e.attrs['aria-pressed']);
            await find(open(), e => e.tag === 'button' && text(e) === 'Save answer')[0].listeners.click();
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
    public void A_question_asked_again_shows_the_earlier_answer_and_three_buttons_and_Close_task_ends_it()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const card = () => rows().find(e => has(e, 'open'));
            const before = text(card());
            const buttons = find(card(), e => e.tag === 'button' || (e.tag === 'a' && e.attrs['data-action'])).map(text);
            const answerForms = find(card(), e => e.attrs['data-option']).length;
            const edit = find(card(), e => e.attrs['data-action'] === 'edit-task')[0].attrs.href;
            await find(card(), e => e.attrs['data-action'] === 'close-task')[0].listeners.click();
            await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            const left = rows().length;
            stop();
            console.log(JSON.stringify({ before, buttons, answerForms, edit, posts, left }));
            """, AskedAgainApi);
        if (r is not { } v) return;
        var before = v.GetProperty("before").GetString()!;
        Assert.Contains("Asked again after your answer at", before, StringComparison.Ordinal);
        Assert.Contains("Option A: Close as implemented", before, StringComparison.Ordinal);
        Assert.Equal(["Close task", "Back to the pool with a note", "Edit the task"], v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("answerForms").GetInt32());
        Assert.Equal("#/p/k/tasks/448", v.GetProperty("edit").GetString());
        Assert.Equal("/projects/k/tasks/448/close", Assert.Single(v.GetProperty("posts").EnumerateArray()).GetProperty("url").GetString());
        Assert.Equal(0, v.GetProperty("left").GetInt32());
    }

    private const string ParkedApi = """
        export const calls = [];
        let items = ['10', '11', '12', '13'].map(id => ({ kind: 'parked', id, title: 'Task ' + id, createdAt: '2026-11-29T09:00:00Z',
          parkReason: 'The merge gate rejected the change (1 finding(s)):\n- [evidence.review] x\nThe reviewer asked for:\n- Add a test for X', leftover: 'Add a test for X', question: null, approval: id === '10' ? 'code: 1 person needed. A person still merges.' : null }));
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
    public void A_parked_card_shows_the_leftover_and_each_ending_removes_it_Retry_sends_the_note()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const row = id => rows().find(e => e.attrs['data-id'] === id);
            const act = (id, name) => find(row(id), e => e.attrs['data-action'] === name)[0];
            const buttons = find(row('10'), e => e.tag === 'button').map(text);
            const leftover = text(find(row('10'), e => e.attrs['data-part'] === 'leftover')[0]);
            const approval = find(row('10'), e => e.attrs['data-part'] === 'approval').map(text);
            const noApproval = find(row('11'), e => e.attrs['data-part'] === 'approval').length;
            const pipelineLink = find(row('10'), e => e.tag === 'a' && text(e) === 'Open in Pipeline').length;
            await act('10', 'retry-with-note').listeners.click();
            await flush();
            const withoutNote = api.calls.filter(c => c.method === 'POST').length;
            find(row('10'), e => e.attrs['data-part'] === 'retry-note')[0].value = 'Use the new helper.';
            await act('10', 'retry-with-note').listeners.click();
            await flush();
            await act('11', 'close-done').listeners.click();
            await flush();
            await act('12', 'close-not-needed').listeners.click();
            await flush();
            await act('13', 'take-it').listeners.click();
            await flush();
            const posts = api.calls.filter(c => c.method === 'POST');
            const left = rows().length;
            stop();
            console.log(JSON.stringify({ buttons, leftover, approval, noApproval, pipelineLink, withoutNote, posts, left }));
            """, ParkedApi);
        if (r is not { } v) return;
        Assert.Equal(["Retry with a note", "Close as done", "Close (not needed)", "Take it myself"], v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Add a test for X", v.GetProperty("leftover").GetString());
        Assert.Equal(["Approval: code: 1 person needed. A person still merges."], v.GetProperty("approval").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("noApproval").GetInt32());
        Assert.Equal(1, v.GetProperty("pipelineLink").GetInt32());
        Assert.Equal(0, v.GetProperty("withoutNote").GetInt32());
        var posts = v.GetProperty("posts").EnumerateArray().ToList();
        Assert.Equal(
            ["/projects/k/pool/parked/10/retry", "/projects/k/pool/parked/11/close-done", "/projects/k/pool/parked/12/close-not-needed", "/projects/k/pool/parked/13/take"],
            posts.Select(p => p.GetProperty("url").GetString()));
        Assert.Equal("Use the new helper.", posts[0].GetProperty("body").GetProperty("text").GetString());
        Assert.Equal(0, v.GetProperty("left").GetInt32());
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
        Assert.Equal(["t|", "w-id|#524", "w|The merge gate rejected the change (1 finding).", "a|Task problem, not Autopilot", "link undo|Undo"],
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
        Assert.Contains("The merge gate rejected the change (1 finding).", v.GetProperty("full").GetString(), StringComparison.Ordinal);
        Assert.Contains("Task problem, not Autopilot", v.GetProperty("full").GetString(), StringComparison.Ordinal);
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
        Assert.Matches(@"\.inbox \.dec \.w \{[^}]*text-overflow: ellipsis", css);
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
}
