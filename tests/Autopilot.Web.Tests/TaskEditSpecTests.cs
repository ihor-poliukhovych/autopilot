using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Runs the real Spec tab (js/taskedit-spec.js and the tabs strip) in Node on a tiny fake DOM. Does nothing without Node.</summary>
public sealed class TaskEditSpecTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.value = ''; this.disabled = false; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          remove() {}
          replaceChildren(...c) { this.children = c; }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { if (!this.disabled) this.fire('click'); }
          focus() {}
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        const toasts = new El('div');
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t), getElementById: () => toasts };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const cls = (el, c) => all(el).filter(e => e.className.split(' ').includes(c));
        const part = (el, p) => all(el).filter(e => e.attrs['data-part'] === p);
        const tick = () => new Promise(r => setTimeout(r, 0));
        """;

    private static JsonElement? Run(string body)
    {
        var spec = new Uri(WwwrootFiles.FullPath("js/taskedit-spec.js")).AbsoluteUri;
        var tabs = new Uri(WwwrootFiles.FullPath("js/taskedit-tabs.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst s = await import('{spec}'); const t = await import('{tabs}');\n{body}";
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

    private const string Setup = """
        const full = { isUi: true, hasMockup: true, noMockupLabel: false, hasSpec: true, mockup: 'docs/design/task-7-mockup.html',
          requirements: ['Change opens a dialog.', 'Escape closes it.'], uxAndUi: ['Light and dark, 375px.'],
          decisions: [{ question: 'Confirm on close?', answer: 'Yes, only with unsaved changes.' }] };
        const bare = { isUi: true, hasMockup: false, noMockupLabel: false, hasSpec: false, mockup: null, requirements: [], uxAndUi: [], decisions: [] };
        """;

    [Fact]
    public void A_task_with_a_spec_shows_its_parts_and_the_mockup_path()
    {
        var r = Run(Setup + """
            const el = s.specPanel({ spec: full, projectKey: 'p', id: 7, addToPool: async () => {} });
            console.log(JSON.stringify([cls(el, 'te-spec-label').map(e => e.textContent), cls(el, 'te-spec-list')[0].children.map(e => e.textContent),
              part(el, 'te-spec-mockup-path')[0].textContent, cls(el, 'te-spec-list')[2].children[0].textContent, part(el, 'te-spec-kind')[0].textContent, part(el, 'te-spec-nomockup').length]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Requirements","UX and UI","Mockup","Decided by Autopilot"],["Change opens a dialog.","Escape closes it."],"docs/design/task-7-mockup.html","Question: Confirm on close? Answer: Yes, only with unsaved changes.","UI task",0]""", r.Value.GetRawText());
    }

    [Fact]
    public void A_ui_task_with_no_mockup_says_so_and_the_button_adds_it_to_the_pool_once_per_click()
    {
        var r = Run(Setup + """
            let calls = 0;
            const el = s.specPanel({ spec: bare, projectKey: 'p', id: 7, addToPool: async () => { calls++; } });
            const button = part(el, 'te-spec-add')[0];
            button.click(); await tick(); await tick();
            console.log(JSON.stringify([part(el, 'te-spec-nomockup')[0].textContent, button.textContent, calls, button.disabled, cls(el, 'te-spec-hint')[0].textContent, part(el, 'te-spec-empty')[0].textContent]));
            """);
        if (r is null) return;
        Assert.Equal("""["No mockup yet","Add to the pool",1,false,"The Spec step makes the mockup first.","No Spec yet. The Spec step writes it, with a mockup, before the task is built."]""", r.Value.GetRawText());
    }

    [Fact]
    public void The_default_request_is_the_pool_add_of_the_task_list()
    {
        var r = Run(Setup + """
            const calls = [];
            globalThis.fetch = async (url, init) => { calls.push([String(url), init && init.method, init && init.body]); return { ok: true, status: 200, headers: { get: () => 'application/json' }, json: async () => ({}), text: async () => '{}' }; };
            const el = s.specPanel({ spec: bare, projectKey: 'my proj', id: 7 });
            part(el, 'te-spec-add')[0].click(); await tick(); await tick();
            console.log(JSON.stringify(calls));
            """);
        if (r is null) return;
        var call = r.Value[0];
        Assert.EndsWith("/projects/my%20proj/pool", call[0].GetString(), StringComparison.Ordinal);
        Assert.Equal("POST", call[1].GetString());
        Assert.Equal("""{"id":"7"}""", call[2].GetString());
    }

    [Fact]
    public void The_tabs_strip_gets_a_spec_tab_only_when_a_spec_panel_is_given()
    {
        var r = Run(Setup + """
            const panel = s.specPanel({ spec: full, projectKey: 'p', id: 7, addToPool: async () => {} });
            const withSpec = t.tabsStrip({ history: [], comments: [], postComment: async () => ({}), spec: panel });
            const without = t.tabsStrip({ history: [], comments: [], postComment: async () => ({}) });
            withSpec.buttons.Spec.click();
            console.log(JSON.stringify([Object.keys(withSpec.buttons), Object.keys(without.buttons), withSpec.panels.Spec.hidden, withSpec.panels.History.hidden, withSpec.buttons.Spec.getAttribute('aria-selected')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["History","Comments","Spec"],["History","Comments"],false,true,"true"]""", r.Value.GetRawText());
    }
}
