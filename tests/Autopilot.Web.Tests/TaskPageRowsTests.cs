namespace Autopilot.Web.Tests;

/// <summary>Task 649: on the task page questions open in full, the gate report is a clear row, the result is a chip and a button, and the models are read only.</summary>
public sealed class TaskPageRowsTests
{
    private const string Questions = """
        const { questionsBlock } = await import('./pipeline.js');
        const list = [
          { question: 'Where is the cause: server or client?', askedAt: '2026-12-01T17:00:00', answer: 'Option A: widen the paths', answeredAt: '2026-12-01T17:45:00' },
          { question: 'Front end only, or also the store migration?', askedAt: '2026-12-02T09:12:00', answer: null },
        ];
        """;

    private static string[] Strings(System.Text.Json.JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void An_answered_question_is_a_row_that_opens_to_its_full_text_and_a_green_answer()
    {
        var r = PipelineLiveStepsTests.RunNode(Questions + """
            const card = document.createElement('div');
            const block = questionsBlock(list, card, { key: 'k', taskId: 7, onChanged: async () => {} });
            const rows = find(block, e => e.tag === 'details');
            const answered = rows[0];
            console.log(JSON.stringify({
              rows: rows.length,
              summary: find(answered, e => e.tag === 'summary').length,
              answeredOpen: !!answered.open,
              full: find(answered, e => has(e, 'full')).map(text),
              quote: find(answered, e => has(e, 'ans')).map(text),
              change: find(answered, e => e.attrs['data-action'] === 'change-answer').length,
              count: find(block, e => has(e, 'open-count')).map(text),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(2, v.GetProperty("rows").GetInt32());
        Assert.Equal(1, v.GetProperty("summary").GetInt32());
        Assert.False(v.GetProperty("answeredOpen").GetBoolean());
        Assert.Equal(["Where is the cause: server or client?"], v.GetProperty("full").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Option A: widen the paths", v.GetProperty("quote")[0].GetString());
        Assert.Contains("Your answer", v.GetProperty("quote")[0].GetString());
        Assert.Equal(0, v.GetProperty("change").GetInt32()); // a question waits: nothing can be changed yet
        Assert.Equal(["1 open"], v.GetProperty("count").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_open_question_is_always_open_with_its_full_text_and_the_answer_card()
    {
        var r = PipelineLiveStepsTests.RunNode(Questions + """
            const card = document.createElement('div'); card.setAttribute('data-own', 'card');
            const block = questionsBlock(list, card);
            const open = find(block, e => e.attrs['data-part'] === 'open-question')[0];
            const summary = find(open, e => e.tag === 'summary')[0];
            let prevented = false;
            summary.listeners.click({ preventDefault: () => { prevented = true; } });
            console.log(JSON.stringify({ open: !!open.open, prevented, full: find(open, e => has(e, 'full')).map(text),
              card: find(open, e => e.attrs['data-own'] === 'card').length }));
            """);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("open").GetBoolean());
        Assert.True(v.GetProperty("prevented").GetBoolean()); // a click cannot close it
        Assert.Equal(["Front end only, or also the store migration?"], v.GetProperty("full").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("card").GetInt32());
    }

    [Fact]
    public void When_nothing_waits_the_last_answer_can_be_changed_through_the_answer_endpoint()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { questionsBlock } = await import('./pipeline.js');
            const api = await import('./api.js');
            let changed = 0;
            const block = questionsBlock([{ question: 'Q1?', answer: 'A1' }, { question: 'Q2?', answer: 'A2' }], null, { key: 'my key', taskId: 7, onChanged: async () => { changed++; } });
            const changes = find(block, e => e.attrs['data-action'] === 'change-answer');
            changes[0].listeners.click();
            const save = find(block, e => e.attrs['data-action'] === 'save-new-answer')[0];
            await save.listeners.click();
            await new Promise(r => setImmediate(r));
            console.log(JSON.stringify({ changes: changes.length, calls: api.calls, changed }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("changes").GetInt32()); // only the last answered question
        var call = Assert.Single(v.GetProperty("calls").EnumerateArray());
        Assert.Equal("/projects/my%20key/tasks/7/answer", call.GetProperty("url").GetString());
        Assert.Equal("A2", call.GetProperty("body").GetProperty("text").GetString());
        Assert.Equal(1, v.GetProperty("changed").GetInt32());
    }

    [Fact]
    public void The_gate_report_is_a_row_with_one_line_per_check_and_the_failing_one_is_red()
    {
        var api = """
            export const calls = [];
            export const get = async url => ({ run: { id: 9, gateVerdict: 'rejected' }, base: 'main 0123456789abcdef',
              gate: { outcome: 'Rejected', highRisk: false, buildSucceeded: true, testsSucceeded: false, testCountsKnown: false, filesChanged: 6,
                sourceLinesChanged: 214, testLinesChanged: 38, findings: [{ ruleId: 'size', message: 'Too many files' }], files: [] },
              report: 'Tests failed', gateLog: 'error CS1002' });
            export const post = async () => ({}); export const put = async () => ({});
            """;
        var r = PipelineLiveStepsTests.RunNode("""
            const { gateSection } = await import('./pipeline.js');
            const el = gateSection('k', { id: 9, gateVerdict: 'rejected', finishedAt: '2026-12-01T18:30:00' });
            await new Promise(r => setImmediate(r));
            await new Promise(r => setImmediate(r));
            console.log(JSON.stringify({
              tag: el.tag, summary: text(find(el, e => e.tag === 'summary')[0]),
              lines: find(el, e => e.tag === 'div' && e.kids.length === 2 && has(e.kids[0], 'k')).map(text),
              red: find(el, e => has(e, 'bad')).map(text),
              folds: find(el, e => e.tag === 'summary' && !has(e, 'q-sum')).map(text),
              diff: find(el, e => e.attrs['data-action'] === 'open-gate-diff').map(e => e.attrs.href),
            }));
            """, api);
        if (r is not { } v) return;
        Assert.Equal("details", v.GetProperty("tag").GetString());
        var summary = v.GetProperty("summary").GetString()!;
        Assert.StartsWith("Gate · run #9 · rejected", summary);
        Assert.Contains("tests failed", summary);
        Assert.Contains("6 files", summary);
        var lines = v.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains(lines, l => l.StartsWith("Tests") && l.Contains("Tests failed"));
        Assert.Contains(lines, l => l.StartsWith("Size") && l.Contains("6 files"));
        Assert.Contains(lines, l => l.StartsWith("Paths"));
        Assert.Contains(v.GetProperty("red").EnumerateArray().Select(x => x.GetString()!), l => l.StartsWith("Tests") && !l.StartsWith("Paths"));
        Assert.DoesNotContain(v.GetProperty("red").EnumerateArray().Select(x => x.GetString()!), l => l.StartsWith("Paths"));
        Assert.Contains("Build and test log (end)", v.GetProperty("folds").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("/runs/9/system-diff", Assert.Single(v.GetProperty("diff").EnumerateArray()).GetString());
    }

    [Fact]
    public void The_result_is_a_chip_and_the_next_action_is_a_button()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { resultRows } = await import('./taskquestions.js');
            let clicked = 0;
            const rows = resultRows({ result: 'Rejected by the gate', note: 'reviewer asked for changes', next: { label: 'Retry', onclick: () => { clicked++; } } });
            const chip = find(rows, e => has(e, 'chip'))[0];
            find(rows, e => e.attrs['data-action'] === 'result-next')[0].listeners.click();
            const empty = resultRows({ result: '–', note: '–', next: null });
            console.log(JSON.stringify({ chip: [...chip.set].join(' '), note: text(find(rows, e => e.attrs['data-row'] === 'note')[0]),
              button: text(find(rows, e => e.tag === 'button')[0]), clicked, emptyChips: find(empty, e => has(e, 'chip')).length, emptyButtons: find(empty, e => e.tag === 'button').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal("chip bad", v.GetProperty("chip").GetString());
        Assert.Equal("reviewer asked for changes", v.GetProperty("note").GetString());
        Assert.Equal("Retry", v.GetProperty("button").GetString());
        Assert.Equal(1, v.GetProperty("clicked").GetInt32());
        Assert.Equal(0, v.GetProperty("emptyChips").GetInt32());
        Assert.Equal(0, v.GetProperty("emptyButtons").GetInt32());
    }

    [Fact]
    public void The_models_on_the_task_page_are_read_only_with_a_link_to_the_project_settings()
    {
        var api = """
            export const get = async () => ({ model: null, effort: 'high', roles: [{ role: 'triage', model: 'Opus 5.5' }, { role: 'implementer', model: 'Sonnet 5.5' }], knownModels: [], efforts: [], problems: [] });
            export const post = async () => ({}); export const put = async () => { throw new Error('nothing is written'); };
            """;
        var r = PipelineLiveStepsTests.RunNode("""
            const { modelPanel } = await import('./modelpanel.js');
            const panel = modelPanel({ url: '/x/tasks/7/models', level: 'task', settingsHref: '#/p/k/settings' });
            await new Promise(r => setImmediate(r));
            console.log(JSON.stringify({ text: text(panel), selects: find(panel, e => e.tag === 'select').length, buttons: find(panel, e => e.tag === 'button').length,
              forms: find(panel, e => e.tag === 'form').length, href: find(panel, e => e.attrs['data-action'] === 'change-models').map(e => e.attrs.href) }));
            """, api);
        if (r is not { } v) return;
        var t = v.GetProperty("text").GetString()!;
        Assert.Contains("Triage Opus 5.5", t);
        Assert.Contains("Implementer Sonnet 5.5", t);
        Assert.Contains("Change in project settings", t);
        Assert.Equal(0, v.GetProperty("selects").GetInt32());
        Assert.Equal(0, v.GetProperty("buttons").GetInt32());
        Assert.Equal(0, v.GetProperty("forms").GetInt32());
        Assert.Equal(["#/p/k/settings"], v.GetProperty("href").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_task_page_hook_writes_no_model_label_any_more()
    {
        var tasks = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        Assert.Contains("level: 'task', settingsHref", tasks);
        Assert.DoesNotContain("level: 'task', onSaved", tasks);
    }

    [Fact]
    public void An_unanswered_question_with_no_card_is_a_closed_grey_row_and_not_counted_as_open()
    {
        var r = PipelineLiveStepsTests.RunNode(Questions + """
            const block = questionsBlock(list, null);
            const stale = find(block, e => e.attrs['data-part'] === 'stale-question')[0];
            console.log(JSON.stringify({ stale: !!stale, open: stale ? !!stale.open : null, text: stale ? text(find(stale, e => e.tag === 'summary')[0]) : '',
              mark: stale ? [...find(stale, e => has(e, 'mk'))[0].set].join(' ') : '',
              openRows: find(block, e => e.attrs['data-part'] === 'open-question').length, openCount: find(block, e => has(e, 'open-count')).length,
              head: text(find(block, e => has(e, 'c'))[0]) }));
            """);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("stale").GetBoolean());
        Assert.False(v.GetProperty("open").GetBoolean());
        Assert.Contains("not answered · no longer waiting", v.GetProperty("text").GetString());
        Assert.Equal("mk none", v.GetProperty("mark").GetString());
        Assert.Equal(0, v.GetProperty("openRows").GetInt32());
        Assert.Equal(0, v.GetProperty("openCount").GetInt32());
        Assert.Equal("2", v.GetProperty("head").GetString());
    }

    [Fact]
    public void With_a_card_the_unanswered_question_is_still_open_and_counted()
    {
        var r = PipelineLiveStepsTests.RunNode(Questions + """
            const card = document.createElement('div');
            const block = questionsBlock(list, card);
            console.log(JSON.stringify({ stale: find(block, e => e.attrs['data-part'] === 'stale-question').length,
              open: find(block, e => e.attrs['data-part'] === 'open-question').length, count: find(block, e => has(e, 'open-count')).map(text) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("stale").GetInt32());
        Assert.Equal(1, v.GetProperty("open").GetInt32());
        Assert.Equal(["1 open"], Strings(v.GetProperty("count")));
    }

    [Fact]
    public void A_needs_human_task_without_options_still_gets_a_free_text_box_and_Save_answer()
    {
        var api = """
            export const calls = [];
            export const get = async url => url.endsWith('/needs-human')
              ? [{ id: '7', title: 'Seven', question: 'Which way?', stale: false, canAnswer: true, options: [], recommended: null, inPool: false }] : {};
            export const post = async (url, body) => { calls.push({ url, body }); return {}; };
            export const put = async () => ({});
            """;
        var r = PipelineLiveStepsTests.RunNode("""
            const needs = await import('./needs.js');
            const view = document.createElement('div');
            const stop = await needs.render({ view, key: 'k', only: '7', quiet: true, openOnly: true });
            console.log(JSON.stringify({ options: find(view, e => e.attrs['data-option']).length, boxes: find(view, e => e.tag === 'textarea').length,
              save: find(view, e => e.tag === 'button' && /^Save/.test(text(e))).map(text) }));
            stop();
            """, api);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("options").GetInt32());
        Assert.Equal(1, v.GetProperty("boxes").GetInt32());
        Assert.Equal(1, v.GetProperty("save").GetArrayLength());
    }
}
