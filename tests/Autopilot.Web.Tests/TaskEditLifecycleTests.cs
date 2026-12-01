using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// New-task mode, the first save, Close and Reopen of the task edit page (js/taskedit-header.js, js/taskedit.js,
/// js/taskedit-panel.js, js/taskedit-actions.js), run in Node on a tiny fake DOM. Does nothing without Node.
/// </summary>
public sealed class TaskEditLifecycleTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.style = {}; this.disabled = false; this.readOnly = false; this.hidden = false; this.value = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren(...c) { this.children = [...c]; }
          async click() { if (this.disabled) return; for (const f of this.listeners.click || []) await f({}); }
          fire(t) { for (const f of this.listeners[t] || []) f({}); }
          find(part) { if (this.attrs['data-part'] === part) return this; for (const c of this.children) { const r = c.find?.(part); if (r) return r; } return null; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const type = (el, v) => { const t = el.find('te-title'); t.value = v; t.fire('input'); };
        const sec = (page, name) => page.panel.sections[name];
        const secState = s => [s.children[0].disabled, s.children[0].getAttribute('aria-expanded'), s.children[0].children[1].textContent];
        """;

    private static JsonElement? Run(string body)
    {
        string Uri(string f) => new Uri(WwwrootFiles.FullPath("js/" + f)).AbsoluteUri;
        var script = FakeDom + $"\nconst S = await import('{Uri("taskedit-store.js")}'); const H = await import('{Uri("taskedit-header.js")}');"
            + $" const T = await import('{Uri("taskedit.js")}'); const A = await import('{Uri("taskedit-actions.js")}');\n{body}";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    [Fact]
    public void New_task_mode_shows_New_Draft_a_placeholder_and_disabled_actions()
    {
        var r = Run("const p = T.renderShell(null, { isNew: true }); const e = p.header;"
            + "console.log(JSON.stringify([e.find('te-number').textContent, e.find('te-state').textContent, e.find('te-title').getAttribute('placeholder'),"
            + " e.find('te-triage').disabled, e.find('te-add-pool').disabled, e.find('te-close').disabled, e.find('te-save').disabled, p.getAttribute('data-task')]));");
        if (r is null) return;
        Assert.Equal("[\"New\",\"Draft\",\"Title of the new task\",true,true,true,true,\"new\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Save_is_disabled_while_the_title_is_empty_or_blank_and_enabled_once_filled()
    {
        var r = Run("const p = T.renderShell(null, { isNew: true, actions: { create: async () => ({ number: 1 }) } }); const e = p.header; const s = () => e.find('te-save').disabled; const o = [s()];"
            + "type(e, '   '); o.push(s()); type(e, 'Fix the login page'); o.push(s()); type(e, ''); o.push(s()); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[true,true,false,true]", r.Value.GetRawText());
    }

    [Fact]
    public void Blank_title_save_click_does_not_create()
    {
        var r = Run("let calls = 0; const p = T.renderShell(null, { isNew: true, actions: { create: async () => { calls++; return { number: 1 }; } } });"
            + "const e = p.header; type(e, ' '); const save = e.find('te-save'); save.disabled = false; await save.click(); console.log(JSON.stringify([calls, e.find('te-number').textContent]));");
        if (r is null) return;
        Assert.Equal("[0,\"New\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Triage_and_Pool_sections_are_collapsed_and_say_after_the_first_save()
    {
        var r = Run("const p = T.renderShell(null, { isNew: true }); const t = sec(p, 'Triage'); await t.children[0].click(); t.children[0].listeners.click[0]({});"
            + "console.log(JSON.stringify([secState(t), secState(sec(p, 'Pool')), secState(sec(p, 'Labels'))[0]]));");
        if (r is null) return;
        Assert.Equal("[[true,\"false\",\"after the first save\"],[true,\"false\",\"after the first save\"],false]", r.Value.GetRawText());
    }

    [Fact]
    public void First_save_posts_to_the_create_endpoint_and_switches_to_the_saved_task()
    {
        var r = Run("const calls = []; const post = async (path, body) => { calls.push([path, body]); return { number: 412, title: body.title }; };"
            + "let told = null; const p = T.renderShell(null, { isNew: true, actions: A.taskActions('demo', { post }), onTriage: async () => {}, onAddToPool: async () => {}, onCreated: t => { told = t.number; } }); const e = p.header;"
            + "type(e, '  Fix the login page '); await e.find('te-save').click();"
            + "console.log(JSON.stringify([calls, e.find('te-number').textContent, e.find('te-state').textContent, e.find('te-triage').disabled, e.find('te-add-pool').disabled,"
            + " e.find('te-close').disabled, e.find('te-unsaved').textContent, secState(sec(p, 'Triage')), secState(sec(p, 'Pool')), p.getAttribute('data-task'), told, e.find('te-error').textContent]));");
        if (r is null) return;
        Assert.Equal("[[[\"/projects/demo/tasks\",{\"title\":\"Fix the login page\",\"body\":\"\",\"labels\":[]}]],\"#412\",\"Open\",false,false,false,\"All changes saved\","
            + "[false,\"false\",\"\"],[false,\"false\",\"\"],\"412\",412,\"\"]", r.Value.GetRawText());
    }

    [Fact]
    public void After_the_first_save_the_next_save_uses_onSave_not_create()
    {
        var r = Run("let creates = 0; let saves = 0; const p = T.renderShell(null, { isNew: true, onSave: async () => { saves++; }, actions: { create: async () => { creates++; return { number: 7 }; } } });"
            + "const e = p.header; type(e, 'A'); await e.find('te-save').click(); type(e, 'B'); await e.find('te-save').click(); console.log(JSON.stringify([creates, saves]));");
        if (r is null) return;
        Assert.Equal("[1,1]", r.Value.GetRawText());
    }

    [Fact]
    public void Failed_first_save_stays_in_new_mode_keeps_values_and_shows_the_error()
    {
        var r = Run("const p = T.renderShell(null, { isNew: true, actions: { create: async () => { throw new Error('Title is too long.'); } } }); const e = p.header;"
            + "type(e, 'My title'); await e.find('te-save').click();"
            + "console.log(JSON.stringify([e.find('te-number').textContent, e.find('te-state').textContent, e.find('te-title').value, e.find('te-error').textContent,"
            + " e.find('te-save').disabled, e.find('te-close').disabled, e.find('te-unsaved').textContent, secState(sec(p, 'Triage'))[0]]));");
        if (r is null) return;
        Assert.Equal("[\"New\",\"Draft\",\"My title\",\"Title is too long.\",false,true,\"Unsaved: Title\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Close_asks_a_confirm_without_a_reason_and_calls_close()
    {
        var r = Run("const calls = []; const post = async p => { calls.push(p); return { changed: true }; }; const asked = [];"
            + "const p = T.renderShell(12, { actions: A.taskActions('demo', { post }), confirm: async q => { asked.push(q); return true; } }); const e = p.header;"
            + "await e.find('te-close').click();"
            + "console.log(JSON.stringify([asked.length, Object.keys(asked[0]).sort(), typeof asked[0].body, /reason/i.test(JSON.stringify(asked[0])), calls, e.find('te-state').textContent]));");
        if (r is null) return;
        Assert.Equal("[1,[\"body\",\"cancel\",\"confirm\",\"title\"],\"string\",false,[\"/projects/demo/tasks/12/close\"],\"Closed\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Cancelling_the_close_confirm_changes_nothing()
    {
        var r = Run("const calls = []; const e = H.editHeader({ store: S.createChangeStore({ title: { label: 'Title', value: 'A' } }), number: 3,"
            + " onClose: async n => { calls.push(n); }, confirm: async () => false });"
            + "await e.find('te-close').click(); console.log(JSON.stringify([calls, e.find('te-state').textContent, e.find('te-close').textContent]));");
        if (r is null) return;
        Assert.Equal("[[],\"Open\",\"Close\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Closed_task_shows_Closed_and_primary_Reopen_which_calls_reopen()
    {
        var r = Run("const calls = []; const post = async p => { calls.push(p); return { changed: true }; }; let asked = 0;"
            + "const p = T.renderShell(12, { state: 'closed', actions: A.taskActions('demo', { post }), confirm: async () => { asked++; return true; } }); const e = p.header;"
            + "const b = e.find('te-close'); const o = [e.find('te-state').textContent, b.textContent, b.className.split(' ').includes('primary'), e.find('te-save').className.split(' ').includes('primary')];"
            + "await b.click(); o.push(calls, asked, e.find('te-state').textContent, b.textContent, b.className.split(' ').includes('primary')); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[\"Closed\",\"Reopen\",true,false,[\"/projects/demo/tasks/12/reopen\"],0,\"Open\",\"Close\",false]", r.Value.GetRawText());
    }

    [Fact]
    public void Failed_close_keeps_the_state_and_shows_the_error()
    {
        var r = Run("const e = H.editHeader({ store: S.createChangeStore({ title: { label: 'Title', value: 'A' } }), number: 3,"
            + " onClose: async () => { throw new Error('Cannot close.'); }, confirm: async () => true });"
            + "await e.find('te-close').click(); console.log(JSON.stringify([e.find('te-state').textContent, e.find('te-error').textContent]));");
        if (r is null) return;
        Assert.Equal("[\"Open\",\"Cannot close.\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Without_actions_Close_Reopen_and_first_Save_are_disabled_and_change_nothing()
    {
        var r = Run("let asked = 0; const confirm = async () => { asked++; return true; };"
            + "const open = T.renderShell(5, { confirm }).header; const c1 = open.find('te-close'); const o = [c1.disabled]; c1.disabled = false; await c1.click();"
            + "o.push(asked, open.find('te-state').textContent, c1.textContent);"
            + "const shut = T.renderShell(6, { state: 'closed', confirm }).header; const c2 = shut.find('te-close'); o.push(c2.disabled); c2.disabled = false; await c2.click();"
            + "o.push(shut.find('te-state').textContent, c2.textContent);"
            + "const fresh = T.renderShell(null, { isNew: true }).header; type(fresh, 'A title'); const sv = fresh.find('te-save'); o.push(sv.disabled); sv.disabled = false; await sv.click();"
            + "o.push(fresh.find('te-number').textContent, fresh.find('te-state').textContent, fresh.mode.isNew); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[true,0,\"Open\",\"Close\",true,\"Closed\",\"Reopen\",true,\"New\",\"Draft\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Triage_and_Add_to_pool_are_hidden_without_a_handler_and_work_with_one()
    {
        var r = Run("const mk = () => S.createChangeStore({ title: { label: 'Title', value: 'A' } });"
            + "const bare = H.editHeader({ store: mk(), number: 3 }); const o = [bare.find('te-triage').hidden, bare.find('te-triage').disabled, bare.find('te-add-pool').hidden, bare.find('te-add-pool').disabled];"
            + "const calls = []; const e = H.editHeader({ store: mk(), number: 3, onTriage: async () => { calls.push('triage'); }, onAddToPool: async () => { calls.push('pool'); } });"
            + "o.push(e.find('te-triage').hidden, e.find('te-triage').disabled, e.find('te-add-pool').hidden, e.find('te-add-pool').disabled);"
            + "await e.find('te-triage').click(); await e.find('te-add-pool').click(); o.push(calls); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[true,true,true,true,false,false,false,false,[\"triage\",\"pool\"]]", r.Value.GetRawText());
    }

    [Fact]
    public void Live_tasks_page_passes_the_task_actions_to_the_edit_shell()
    {
        var js = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        Assert.Contains("import { taskActions } from './taskedit-actions.js';", js);
        // The phone task bar's back button returns to the task list.
        Assert.Contains("{ actions: taskActions(ctx.key), imageProject: ctx.key, onBack: () => select(null) }", js);
        Assert.Contains("renderShell(sel.id, opts)", js);
    }

    [Fact]
    public void Header_and_shell_stay_free_of_network_and_new_css_uses_tokens()
    {
        foreach (var f in new[] { "taskedit-header.js", "taskedit.js", "taskedit-panel.js", "taskedit-section.js" })
        {
            var js = File.ReadAllText(WwwrootFiles.FullPath("js/" + f));
            Assert.DoesNotContain("fetch(", js);
            Assert.DoesNotContain("api.js", js);
        }
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-error\s*\{[^}]*color: var\(--red\)", css);
        Assert.Matches(@"\.te-title::placeholder\s*\{[^}]*color: var\(--muted\)", css);
        Assert.Matches(@"\.te-section\.is-disabled \.te-head\s*\{[^}]*cursor: default", css);
        foreach (var rule in new[] { ".te-error", ".te-title::placeholder", ".te-section.is-disabled" })
        {
            var start = css.IndexOf(rule, StringComparison.Ordinal);
            var block = css[start..css.IndexOf('}', start)];
            Assert.DoesNotMatch("#[0-9a-fA-F]{3,6}", block);
        }
    }
}
