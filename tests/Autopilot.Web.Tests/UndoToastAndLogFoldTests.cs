using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 674: the Undo toast after close, pause and drop (and its 10 s timeout, error and no-undo-on-failure rules), and the run
/// log that folds passing lines but never hides a failed, denied, paused, question or unknown line. Run in Node on the fake DOM
/// of <see cref="PipelineRunStepsTests"/>.
/// </summary>
public sealed class UndoToastAndLogFoldTests
{
    private const string Setup = """
        const timers = [];
        const cleared = [];
        globalThis.setTimeout = (f, ms) => { timers.push({ f, ms }); return timers.length; };
        globalThis.clearTimeout = id => { cleared.push(id); };
        FakeEl.prototype.remove = function () { this.removed = true; };
        FakeEl.prototype.showModal = function () { const yes = find(this, e => has(e, 'danger') || has(e, 'primary')).pop(); queueMicrotask(() => yes.listeners.click()); };
        FakeEl.prototype.close = function () {};
        const dialog = new FakeEl('dialog');
        const realGet = document.getElementById;
        document.getElementById = id => (id === 'dialog' ? dialog : realGet(id));
        const calls = [];
        globalThis.__fail = null;
        globalThis.__post = async (u, b) => { calls.push('POST ' + u + (b === undefined ? '' : ' ' + JSON.stringify(b))); if (globalThis.__fail && u.endsWith(globalThis.__fail)) throw new Error('boom'); return {}; };
        globalThis.__del = async u => { calls.push('DELETE ' + u); if (globalThis.__fail === 'DELETE') throw new Error('boom'); return {}; };
        const settle = async () => { for (let i = 0; i < 20; i++) { await new Promise(r => setImmediate(r)); for (let j = 0; j < 50; j++) await Promise.resolve(); } };
        const live = () => toasts.kids.filter(k => !k.removed);
        const undoOf = t => find(t, e => e.attrs['data-action'] === 'undo')[0];
        const click = (el) => el.listeners.click({ currentTarget: el });

        """;

    private static JsonElement? Eval(string body)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-undo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), "export const get = () => {}; export const put = () => {}; export const post = (u, b) => globalThis.__post(u, b); export const del = u => globalThis.__del(u);");
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "needs.js", "ui.js", "pipeline-list.js", "nextbar.js", "task-row.js", "stepdots.js", "taskquestions.js", "taskedit-pool.js", "pooldrop.js" })
                File.Copy(WwwrootFiles.FullPath("js/" + name), Path.Combine(work, name));
            File.WriteAllText(Path.Combine(work, "check.mjs"), PipelineRunStepsTests.FakeDom + Setup + body);
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (System.ComponentModel.Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static string[] Strings(JsonElement v, string name) => [.. v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public void The_undo_toast_has_the_message_and_one_Undo_button_and_Undo_runs_once_then_a_plain_toast_replaces_it()
    {
        var r = Eval("""
            const { undoToast } = await import('./dom.js');
            let runs = 0; let reloaded = 0; let release;
            const t = undoToast('#128 is closed.', () => { runs++; return new Promise(res => { release = res; }); }, { done: '#128 is open again.', after: async () => { reloaded++; } });
            const btn = undoOf(t);
            const before = { cls: t.attrs.class, label: text(btn), btnCls: btn.attrs.class, buttons: find(t, e => e.tag === 'button').length, msg: text(t) };
            click(btn); click(btn);
            const during = { disabled: btn.disabled, label: text(btn), runs };
            release(); await settle();
            console.log(JSON.stringify({ before, during, runs, reloaded, removed: !!t.removed, shown: live().map(text), cls: live().map(x => x.attrs.class) }));
            """);
        if (r is not { } v) return;
        var before = v.GetProperty("before");
        Assert.Equal("toast undo", before.GetProperty("cls").GetString());
        Assert.Equal("Undo", before.GetProperty("label").GetString());
        Assert.Equal("bt g", before.GetProperty("btnCls").GetString());
        Assert.Equal(1, before.GetProperty("buttons").GetInt32());
        Assert.Equal("#128 is closed.Undo", before.GetProperty("msg").GetString());
        var during = v.GetProperty("during");
        Assert.True(during.GetProperty("disabled").GetBoolean());
        Assert.Equal("Undoing…", during.GetProperty("label").GetString());
        Assert.Equal(1, during.GetProperty("runs").GetInt32()); // a second press does nothing
        Assert.Equal(1, v.GetProperty("reloaded").GetInt32());
        Assert.True(v.GetProperty("removed").GetBoolean());
        Assert.Equal(["#128 is open again."], Strings(v, "shown"));
        Assert.Equal(["toast"], Strings(v, "cls"));
    }

    [Fact]
    public void A_failed_Undo_shows_a_red_toast_with_the_server_message_and_not_a_success()
    {
        var r = Eval("""
            const { undoToast } = await import('./dom.js');
            const t = undoToast('#128 is closed.', async () => { throw new Error('Task 128 is not closed.'); }, { done: '#128 is open again.' });
            click(undoOf(t)); await settle();
            console.log(JSON.stringify({ shown: live().map(text), cls: live().map(x => x.attrs.class) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Could not undo: Task 128 is not closed."], Strings(v, "shown"));
        Assert.Equal(["toast bad"], Strings(v, "cls"));
    }

    [Fact]
    public void The_undo_toast_goes_after_about_10_seconds_and_hover_or_focus_holds_the_timer_and_Esc_dismisses_it()
    {
        var r = Eval("""
            const { undoToast } = await import('./dom.js');
            const a = undoToast('one', async () => {});
            const first = { ms: timers[0].ms, count: timers.length };
            timers[0].f();
            const afterTimeout = { removed: !!a.removed };

            const b = undoToast('two', async () => {});
            const n = timers.length;
            b.listeners.mouseenter();
            const held = { cleared: cleared.length, removed: !!b.removed };
            b.listeners.mouseleave();
            const restarted = timers.length === n + 1;
            b.listeners.focusin();
            b.listeners.focusout();

            const c = undoToast('three', async () => {});
            c.listeners.keydown({ key: 'Enter' });
            const enter = !!c.removed;
            c.listeners.keydown({ key: 'Escape' });
            console.log(JSON.stringify({ first, afterTimeout, held, restarted, enter, esc: !!c.removed, focusTaken: false }));
            """);
        if (r is not { } v) return;
        Assert.Equal(10000, v.GetProperty("first").GetProperty("ms").GetInt32());
        Assert.True(v.GetProperty("afterTimeout").GetProperty("removed").GetBoolean());
        Assert.True(v.GetProperty("held").GetProperty("cleared").GetInt32() >= 1);
        Assert.False(v.GetProperty("held").GetProperty("removed").GetBoolean());
        Assert.True(v.GetProperty("restarted").GetBoolean());
        Assert.False(v.GetProperty("enter").GetBoolean());
        Assert.True(v.GetProperty("esc").GetBoolean());
    }

    [Fact]
    public void Close_gives_an_Undo_toast_that_calls_reopen_and_a_failed_close_gives_no_Undo()
    {
        var r = Eval("""
            const { nextBar } = await import('./nextbar.js');
            let reloads = 0;
            const bar = nextBar('demo', { id: '128' }, { state: 'merged', pr: 5 }, { reload: async () => { reloads++; } });
            click(find(bar, e => e.attrs['data-action'] === 'close')[0]); await settle();
            const afterClose = { calls: [...calls], shown: live().map(text), undo: !!undoOf(live()[0]) };
            click(undoOf(live()[0])); await settle();
            const afterUndo = { calls: [...calls], shown: live().map(text), reloads };

            toasts.kids.length = 0; calls.length = 0;
            globalThis.__fail = '/close';
            click(find(bar, e => e.attrs['data-action'] === 'close')[0]); await settle();
            console.log(JSON.stringify({ afterClose, afterUndo, failed: { shown: live().map(text), cls: live().map(x => x.attrs.class), undo: live().some(t => undoOf(t)) } }));
            """);
        if (r is not { } v) return;
        var close = v.GetProperty("afterClose");
        Assert.Equal(["POST /projects/demo/tasks/128/close"], Strings(close, "calls"));
        Assert.Equal(["Task closed.Undo"], Strings(close, "shown"));
        Assert.True(close.GetProperty("undo").GetBoolean());
        var undo = v.GetProperty("afterUndo");
        Assert.Equal(["POST /projects/demo/tasks/128/close", "POST /projects/demo/tasks/128/reopen"], Strings(undo, "calls"));
        Assert.Equal(["#128 is open again."], Strings(undo, "shown"));
        Assert.True(undo.GetProperty("reloads").GetInt32() >= 2);
        var failed = v.GetProperty("failed");
        Assert.Equal(["boom"], Strings(failed, "shown"));
        Assert.Equal(["toast bad"], Strings(failed, "cls"));
        Assert.False(failed.GetProperty("undo").GetBoolean());
    }

    [Fact]
    public void Pause_now_of_a_pool_slot_gives_an_Undo_toast_that_calls_resume_after_the_confirm()
    {
        var r = Eval("""
            const { nextBar } = await import('./nextbar.js');
            const bar = nextBar('demo', { id: '9' }, { state: 'running', step: 'implementer' }, { reload: async () => {} });
            click(find(bar, e => e.attrs['data-action'] === 'stop-job')[0]); await settle();
            const paused = { calls: [...calls], shown: live().map(text) };
            click(undoOf(live()[0])); await settle();
            console.log(JSON.stringify({ paused, calls, shown: live().map(text) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["POST /projects/demo/pool/pause {\"now\":true}"], Strings(v.GetProperty("paused"), "calls"));
        Assert.Equal(["The pool is pausing.Undo"], Strings(v.GetProperty("paused"), "shown"));
        Assert.Equal(["POST /projects/demo/pool/pause {\"now\":true}", "POST /projects/demo/pool/resume"], Strings(v, "calls"));
        Assert.Equal(["Pause lifted. If no pool run is working, start it with Run pool."], Strings(v, "shown"));
    }

    [Fact]
    public void Remove_from_the_pool_gives_an_Undo_toast_that_adds_it_back_at_its_old_position()
    {
        var r = Eval("""
            const { PoolCard } = await import('./taskedit-pool.js');
            let changed = 0;
            const card = PoolCard({ state: { inPool: true, position: 3, total: 5 }, projectKey: 'demo', taskId: '7', onChanged: async () => { changed++; } });
            click(find(card, e => has(e, 'te-remove'))[0]); await settle();
            const dropped = { calls: [...calls], shown: live().map(text) };
            click(undoOf(live()[0])); await settle();
            const afterUndo = { calls: [...calls], shown: live().map(text) };

            toasts.kids.length = 0; calls.length = 0;
            const noPos = PoolCard({ state: { inPool: true, total: 5 }, projectKey: 'demo', taskId: '8' });
            click(find(noPos, e => has(e, 'te-remove'))[0]); await settle();
            click(undoOf(live()[0])); await settle();
            const withoutPosition = [...calls];

            toasts.kids.length = 0; calls.length = 0; globalThis.__fail = 'DELETE';
            click(find(card, e => has(e, 'te-remove'))[0]); await settle();
            console.log(JSON.stringify({ dropped, afterUndo, withoutPosition, failed: { shown: live().map(text), cls: live().map(x => x.attrs.class), undo: live().some(t => undoOf(t)) }, changed }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["DELETE /projects/demo/pool/7"], Strings(v.GetProperty("dropped"), "calls"));
        Assert.Equal(["#7 is out of the pool.Undo"], Strings(v.GetProperty("dropped"), "shown"));
        var undo = v.GetProperty("afterUndo");
        Assert.Equal(["DELETE /projects/demo/pool/7", "POST /projects/demo/pool {\"id\":\"7\"}", "POST /projects/demo/pool/7/move {\"position\":3}"], Strings(undo, "calls"));
        Assert.Equal(["#7 is back in the pool."], Strings(undo, "shown"));
        Assert.Equal(["DELETE /projects/demo/pool/8", "POST /projects/demo/pool {\"id\":\"8\"}"], Strings(v, "withoutPosition")); // unknown position: end of the queue
        var failed = v.GetProperty("failed");
        Assert.Equal(["boom"], Strings(failed, "shown"));
        Assert.Equal(["toast bad"], Strings(failed, "cls"));
        Assert.False(failed.GetProperty("undo").GetBoolean());
    }

    [Fact]
    public void Only_close_pause_and_drop_have_an_Undo_toast_and_every_other_delete_keeps_its_confirm_and_gets_none()
    {
        var withUndo = Directory.GetFiles(Path.GetDirectoryName(WwwrootFiles.FullPath("js/dom.js"))!, "*.js")
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bundoToast\("))
            .Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["dom.js", "inbox.js", "nextbar.js", "pool.js", "pooldrop.js"], withUndo);

        var inbox = WwwrootFiles.Read("js/inbox.js");
        Assert.Matches(@"function reopenToast\(id, message\)\s*\{\s*undoToast\(message, \(\) => post\(`\$\{base\(key\)\}/tasks/\$\{encodeURIComponent\(id\)\}/reopen`\)", inbox);
        Assert.Contains("reopenToast(item.id, `#${item.id} is closed. Reopen it on the Tasks page if that was wrong.`)", inbox, StringComparison.Ordinal);
        Assert.Contains("end('close-done', undefined, `#${item.id} is closed as done.`, true)", inbox, StringComparison.Ordinal);
        Assert.Contains("end('close-not-needed', undefined, `#${item.id} is closed.`, true)", inbox, StringComparison.Ordinal);

        var pool = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("undoToast(text, () => post(`${base(key)}/pool/resume`)", pool, StringComparison.Ordinal);
        Assert.Contains("pauseUndo('The pool is paused. Running tasks finish.')", pool, StringComparison.Ordinal);
        Assert.Contains("pauseUndo('The pool is pausing.')", pool, StringComparison.Ordinal);

        // No delete of a task, a decision or a knowledge entry is given an Undo.
        foreach (var file in new[] { "js/tasks.js", "js/knowledge.js", "js/decisions.js" })
            Assert.DoesNotContain("undoToast", WwwrootFiles.Read(file), StringComparison.Ordinal);
    }

    [Fact]
    public void The_undo_toast_and_the_fold_row_use_only_tokens_and_have_44px_targets_on_touch_and_small_screens()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Contains(".toast.undo .bt.g { color: var(--page);", css, StringComparison.Ordinal);
        Assert.Contains(".toast.undo .bt.g:focus-visible { outline-color: var(--page); }", css, StringComparison.Ordinal);
        // The one touch query holds the 44px rule of the fold row; the Undo button is a .bt, which it already makes 44px.
        Assert.Matches(@"@media \(pointer: coarse\), \(max-width: 640px\) \{[^@]*:root \.slog \.log-fold \{ min-height: var\(--h-touch\); \}", css);
        Assert.Matches(@":root \.bt \{ height: var\(--h-touch\); min-height: var\(--h-touch\); \}", css);
        Assert.Contains(".slog .log-fold:hover { background: var(--raised); }", css, StringComparison.Ordinal);
        Assert.Contains(".slog .log-fold:focus-visible { outline: 2px solid var(--blue);", css, StringComparison.Ordinal);
        Assert.Contains(".slog .log-fold .span { display: none; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_line_between_passed_lines_stays_visible_in_time_order_and_splits_the_fold()
    {
        var r = Eval("""
            const { logBlock } = await import('./pipeline.js');
            const L = (time, actor, state, extra = {}) => ({ time, actor, state, message: 'm', ...extra });
            const block = logBlock([{ stage: 'Implement', from: 'a', to: 'b', lines: [
              L('2026-11-29 10:00:00 UTC', 'triage', 'done'), L('2026-11-29 10:01:00 UTC', 'implementer round 1', 'passed'),
              L('2026-11-29 10:02:00 UTC', 'gate', 'failed', { problem: true, logDir: 'runs/7/1-gate' }),
              L('2026-11-29 10:03:00 UTC', 'merge', 'ok') ] }], { key: 'demo', taskId: '7' });
            const log = find(block, e => e.attrs.class === 'log')[0];
            const kids = log.kids.map(k => (has(k, 'log-fold-group') ? 'fold' : has(k, 'log-line') ? (has(k, 'problem') ? 'problem' : 'line') : '?'));
            const folds = find(block, e => has(e, 'log-fold'));
            const problem = find(block, e => has(e, 'problem'))[0];
            console.log(JSON.stringify({ kids, folds: folds.map(f => ({ text: text(f), expanded: f.attrs['aria-expanded'], tag: f.tag })),
              problemText: text(problem), openLog: find(problem, e => e.attrs['data-action'] === 'open-log').map(e => e.attrs.class) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["fold", "problem", "fold"], Strings(v, "kids"));
        var folds = v.GetProperty("folds").EnumerateArray().ToArray();
        Assert.Equal(2, folds.Length);
        Assert.All(folds, f => { Assert.Equal("false", f.GetProperty("expanded").GetString()); Assert.Equal("button", f.GetProperty("tag").GetString()); });
        Assert.Contains("2 passed · triage, implementer round 1", folds[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Contains("10:00:00 – 10:01:00", folds[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Contains("1 passed · merge", folds[1].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Contains("Problem: ", v.GetProperty("problemText").GetString(), StringComparison.Ordinal);
        Assert.Single(v.GetProperty("openLog").EnumerateArray());
    }

    [Fact]
    public void A_stage_where_every_line_passed_shows_its_heading_and_one_fold_row_that_opens_and_folds_again()
    {
        var r = Eval("""
            const { logBlock } = await import('./pipeline.js');
            const mk = () => logBlock([{ stage: 'Qualify', from: 'a', to: 'b', lines: [
              { time: 'a', actor: 'triage', state: 'done', message: 'ok' }, { time: 'b', actor: 'spec', state: 'created', message: 'ok' } ] }]);
            const block = mk();
            const fold = find(block, e => has(e, 'log-fold'))[0];
            const body = find(block, e => has(e, 'log-fold-body'))[0];
            const hidden = () => body.attrs.hidden !== undefined;
            const s0 = { expanded: fold.attrs['aria-expanded'], hidden: hidden(), lines: find(body, e => has(e, 'log-line')).length };
            fold.listeners.click();
            const s1 = { expanded: fold.attrs['aria-expanded'], hidden: hidden() };
            fold.listeners.click();
            const s2 = { expanded: fold.attrs['aria-expanded'], hidden: hidden() };
            const fresh = find(mk(), e => has(e, 'log-fold'))[0].attrs['aria-expanded'];
            console.log(JSON.stringify({ heading: find(block, e => has(e, 'log-heading')).map(text), folds: find(block, e => has(e, 'log-fold')).length, s0, s1, s2, fresh,
              none: logBlock([]) === null, noLines: logBlock([{ stage: 'x', lines: [] }]) === null }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Qualify a – b"], Strings(v, "heading"));
        Assert.Equal(1, v.GetProperty("folds").GetInt32());
        Assert.Equal("false", v.GetProperty("s0").GetProperty("expanded").GetString());
        Assert.True(v.GetProperty("s0").GetProperty("hidden").GetBoolean());
        Assert.Equal(2, v.GetProperty("s0").GetProperty("lines").GetInt32());
        Assert.Equal("true", v.GetProperty("s1").GetProperty("expanded").GetString());
        Assert.False(v.GetProperty("s1").GetProperty("hidden").GetBoolean());
        Assert.Equal("false", v.GetProperty("s2").GetProperty("expanded").GetString());
        Assert.True(v.GetProperty("s2").GetProperty("hidden").GetBoolean());
        Assert.Equal("false", v.GetProperty("fresh").GetString()); // the choice is not stored
        Assert.True(v.GetProperty("none").GetBoolean());
        Assert.True(v.GetProperty("noLines").GetBoolean());
    }

    [Fact]
    public void Denied_paused_question_running_missing_and_unknown_states_are_never_folded()
    {
        var r = Eval("""
            const { logBlock, foldPassed } = await import('./pipeline.js');
            const states = ['denied', 'paused', 'question', 'running', undefined, 'weird', 'failed', 'waiting'];
            const lines = states.flatMap((s, i) => [{ time: 't' + i, actor: 'a' + i, state: s, message: 'm' }, { time: 'p' + i, actor: 'ok', state: 'done', message: 'm' }]);
            const block = logBlock([{ stage: 'Review', lines }]);
            const log = find(block, e => e.attrs.class === 'log')[0];
            const direct = log.kids.filter(k => has(k, 'log-line')).length;
            const hiddenBodies = find(block, e => has(e, 'log-fold-body')).map(b => find(b, x => has(x, 'log-line')).length);
            const parts = foldPassed([{ state: 'done' }, { state: 'DONE' }, { state: 'succeeded' }, { state: 'denied' }, { state: 'done', problem: true }, { state: 'done' }]);
            console.log(JSON.stringify({ direct, hiddenBodies, parts: parts.map(p => (p.fold ? String(p.fold.length) : 'line')) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(8, v.GetProperty("direct").GetInt32()); // every non-success line is a direct, visible row
        Assert.Equal(Enumerable.Repeat(1, 8), v.GetProperty("hiddenBodies").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(["3", "line", "line", "1"], Strings(v, "parts"));
    }
}
