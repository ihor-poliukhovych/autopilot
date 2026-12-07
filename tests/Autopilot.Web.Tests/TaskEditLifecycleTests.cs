using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// New-task mode, the first save, Close and Reopen of the task edit page (js/taskedit-header.js, js/taskedit.js,
/// js/taskedit-panel.js, js/taskedit-actions.js), run in Node on a tiny fake DOM. Does nothing without Node.
/// </summary>
public sealed class TaskEditLifecycleTests : IClassFixture<NodeRunner>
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

    private readonly NodeRunner node;

    public TaskEditLifecycleTests(NodeRunner node) => this.node = node;

    private JsonElement? Run(string body)
    {
        string Uri(string f) => NodeRunner.Wwwroot("js/" + f);
        var script = FakeDom + $"\nconst S = await import('{Uri("taskedit-store.js")}'); const H = await import('{Uri("taskedit-header.js")}');"
            + $" const T = await import('{Uri("taskedit.js")}'); const A = await import('{Uri("taskedit-actions.js")}');\n{body}";
        return node.RunJson(script);
    }

    [Fact]
    public void New_task_mode_shows_New_Draft_a_placeholder_and_disabled_actions()
    {
        var r = Run("const p = T.renderShell(null, { isNew: true }); const e = p.header;"
            + "console.log(JSON.stringify([e.find('te-number').textContent, e.find('te-state').textContent, e.find('te-title').getAttribute('placeholder'),"
            + " e.find('te-save').disabled, p.getAttribute('data-task')]));");
        if (r is null) return;
        Assert.Equal("[\"New\",\"Draft\",\"Title of the new task\",true,\"new\"]", r.Value.GetRawText());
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
            + "let told = null; const p = T.renderShell(null, { isNew: true, actions: A.taskActions('demo', { post }), onCreated: t => { told = t.number; } }); const e = p.header;"
            + "type(e, '  Fix the login page '); await e.find('te-save').click();"
            + "console.log(JSON.stringify([calls, e.find('te-number').textContent, e.find('te-state').textContent, e.find('te-unsaved').textContent, secState(sec(p, 'Triage')), secState(sec(p, 'Pool')), p.getAttribute('data-task'), told, e.find('te-error').textContent]));");
        if (r is null) return;
        Assert.Equal("[[[\"/projects/demo/tasks\",{\"title\":\"Fix the login page\",\"body\":\"\",\"labels\":[]}]],\"#412\",\"Open\",\"All changes saved\","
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
            + " e.find('te-save').disabled, e.find('te-unsaved').textContent, secState(sec(p, 'Triage'))[0]]));");
        if (r is null) return;
        Assert.Equal("[\"New\",\"Draft\",\"My title\",\"Title is too long.\",false,\"Unsaved: Title\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void The_header_has_no_run_actions_and_still_shows_the_state_pill()
    {
        // Triage, Add to pool, Close and Reopen are the next-step bar of the task panel (D-087), not the edit header.
        var r = Run("const open = T.renderShell(5, { actions: {} }).header; const shut = T.renderShell(6, { state: 'closed' }).header;"
            + "const parts = e => ['te-triage', 'te-add-pool', 'te-close'].map(p => e.find(p));"
            + "const fresh = T.renderShell(null, { isNew: true }).header; type(fresh, 'A title'); const sv = fresh.find('te-save'); const o = [sv.disabled]; sv.disabled = false; await sv.click();"
            + "console.log(JSON.stringify([parts(open), parts(shut), open.find('te-state').textContent, shut.find('te-state').textContent, o, fresh.find('te-state').textContent]));");
        if (r is null) return;
        Assert.Equal("[[null,null,null],[null,null,null],\"Open\",\"Closed\",[true],\"Draft\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Live_tasks_page_passes_the_task_actions_to_the_edit_shell()
    {
        // The Tasks page (js/tasks.js) is rendered with a fake API on the edit route of task 2: it draws the edit shell of
        // that task in the detail column, and on a phone the task bar's back button returns to the task list (the page
        // hands the shell its onBack). The shell reaches the API only through the actions the page gives it.
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const e = env.install({ routes: env.tasksRoutes() });
            globalThis.matchMedia = q => ({ matches: true, media: q });
            const tasks = await import('{{NodeRunner.Wwwroot("js/tasks.js")}}');
            const view = e.element('div');
            await tasks.render({ view, key: 'k', rest: ['2', 'edit'], project: {}, state: {}, go() {}, refreshState() {} });
            await e.settle();
            const detail = view.querySelector('[data-part="task-detail"]');
            const shell = detail.querySelector('.te-page');
            const before = [detail.querySelectorAll('.te-page').length, shell.getAttribute('data-task'), shell.className];
            await view.querySelector('[data-part="te-back"]').click();
            await e.settle();
            console.log(JSON.stringify([before, detail.querySelectorAll('.te-page').length, e.sent.length]));
            """;
        var r = node.RunJson(script);
        if (r is null) return;
        Assert.Equal("""[[1,"2","te-page is-phone"],0,0]""", r.Value.GetRawText());
    }

    [Fact]
    public void Header_and_shell_stay_free_of_network_and_new_css_uses_tokens()
    {
        // A new task is created, its sections opened and a failed first save shown without one request of the shell's own:
        // a fetch that counts its calls stays at zero (the page hands in the actions).
        var r = Run("let fetched = 0; globalThis.fetch = async () => { fetched++; throw new Error('network'); };"
            + "let n = 0; const p = T.renderShell(null, { isNew: true, actions: { create: async () => { if (n++ === 0) throw new Error('Title is too long.'); return { number: 3 }; } } });"
            + "type(p.header, 'First'); await p.header.find('te-save').click(); const failed = p.header.find('te-error').textContent;"
            + "await p.header.find('te-save').click(); await sec(p, 'Labels').children[0].click();"
            + "console.log(JSON.stringify([fetched, failed, p.header.find('te-number').textContent]));");
        if (r is not null) Assert.Equal("""[0,"Title is too long.","#3"]""", r.Value.GetRawText());

        var css = CssSheet.Load();
        Assert.Equal("var(--red)", css.Value(".te-error", "color"));
        Assert.Equal("var(--muted)", css.Value(".te-title::placeholder", "color"));
        Assert.Equal("default", css.Value(".te-section.is-disabled .te-head", "cursor"));
        foreach (var selector in new[] { ".te-error", ".te-title::placeholder", ".te-section.is-disabled" })
            Assert.Empty(css.RawColours("^" + System.Text.RegularExpressions.Regex.Escape(selector)));
    }
}
