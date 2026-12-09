using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Runs the real Investigation tab (js/taskedit-investigation.js and the tabs strip) in Node on a tiny fake DOM. Does nothing without Node.</summary>
public sealed class TaskEditInvestigationTests : IClassFixture<NodeRunner>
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

    private readonly NodeRunner node;

    public TaskEditInvestigationTests(NodeRunner node) => this.node = node;

    private JsonElement? Run(string body)
    {
        var inv = NodeRunner.Wwwroot("js/taskedit-investigation.js");
        var tabs = NodeRunner.Wwwroot("js/taskedit-tabs.js");
        var script = FakeDom + $"\nconst s = await import('{inv}'); const t = await import('{tabs}');\n{body}";
        return node.RunJson(script);
    }

    [Fact]
    public void A_task_with_a_report_shows_it_with_its_outcome_and_the_button_starts_a_new_one()
    {
        var r = Run("""
            let calls = 0;
            const view = { enabled: true, isQuestion: true, hasReport: true, outcome: 'close', markdown: '## Answer No.', stale: false };
            const el = s.investigationPanel({ investigation: view, projectKey: 'p', id: '7', start: async () => { calls++; } });
            const button = part(el, 'te-inv-start')[0];
            button.click(); await tick(); await tick();
            console.log(JSON.stringify([part(el, 'te-inv-report')[0].textContent, part(el, 'te-inv-outcome')[0].textContent, part(el, 'te-inv-kind')[0].textContent, button.textContent, calls, button.disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""["## Answer No.","No change needed","Question","Investigate again",1,false]""", r.Value.GetRawText());
    }

    [Fact]
    public void A_task_without_a_report_says_so_and_a_stale_report_says_the_text_changed()
    {
        var r = Run("""
            const none = s.investigationPanel({ investigation: { enabled: true, isQuestion: true, hasReport: false }, projectKey: 'p', id: '7', start: async () => {} });
            const stale = s.investigationPanel({ investigation: { enabled: true, isQuestion: false, hasReport: true, outcome: 'needs-human', markdown: 'x', stale: true }, projectKey: 'p', id: '7', start: async () => {} });
            console.log(JSON.stringify([part(none, 'te-inv-empty')[0].textContent, part(none, 'te-inv-start')[0].textContent, part(stale, 'te-inv-stale').length, part(stale, 'te-inv-outcome')[0].textContent]));
            """);
        if (r is null) return;
        Assert.Equal("""["Not investigated yet. Autopilot investigates a question after triage; Investigate does it now.","Investigate",1,"A person decides"]""", r.Value.GetRawText());
    }

    [Fact]
    public void With_investigations_off_the_button_is_disabled_and_says_why()
    {
        var r = Run("""
            const el = s.investigationPanel({ investigation: { enabled: false, isQuestion: true, hasReport: false }, projectKey: 'p', id: '7', start: async () => { throw new Error('no'); } });
            const button = part(el, 'te-inv-start')[0];
            console.log(JSON.stringify([button.disabled, part(el, 'te-inv-off')[0].textContent]));
            """);
        if (r is null) return;
        Assert.Equal("""[true,"Investigations are turned off for this project."]""", r.Value.GetRawText());
    }

    [Fact]
    public void The_default_request_posts_to_the_investigate_endpoint_of_the_task()
    {
        var r = Run("""
            const calls = [];
            globalThis.fetch = async (url, init) => { calls.push([String(url), init && init.method]); return { ok: true, status: 202, headers: { get: () => 'application/json' }, json: async () => ({}), text: async () => '{}' }; };
            const el = s.investigationPanel({ investigation: { enabled: true, isQuestion: true, hasReport: false }, projectKey: 'my proj', id: 'A 7' });
            part(el, 'te-inv-start')[0].click(); await tick(); await tick();
            console.log(JSON.stringify(calls));
            """);
        if (r is null) return;
        Assert.EndsWith("/projects/my%20proj/tasks/A%207/investigate", r.Value[0][0].GetString(), StringComparison.Ordinal);
        Assert.Equal("POST", r.Value[0][1].GetString());
    }

    [Fact]
    public void The_tabs_strip_gets_an_investigation_tab_only_when_a_panel_is_given()
    {
        var r = Run("""
            const panel = s.investigationPanel({ investigation: { enabled: true, isQuestion: true, hasReport: false }, projectKey: 'p', id: '7', start: async () => {} });
            const withTab = t.tabsStrip({ history: [], comments: [], postComment: async () => ({}), investigation: panel });
            const without = t.tabsStrip({ history: [], comments: [], postComment: async () => ({}) });
            withTab.buttons.Investigation.click();
            console.log(JSON.stringify([Object.keys(withTab.buttons), Object.keys(without.buttons), withTab.panels.Investigation.hidden, withTab.panels.History.hidden]));
            """);
        if (r is null) return;
        Assert.Equal("""[["History","Comments","Investigation"],["History","Comments"],false,true]""", r.Value.GetRawText());
    }
}
