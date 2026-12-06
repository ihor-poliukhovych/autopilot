using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Runs the real triage card (js/taskedit-triage.js) in Node on a tiny fake DOM. Does nothing without Node.</summary>
public sealed class TaskEditTriageTests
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
          replaceChildren() { this.children = []; }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { if (!this.disabled) this.fire('click'); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const cls = (el, c) => all(el).filter(e => e.className.split(' ').includes(c));
        const texts = (el, c) => cls(el, c).map(e => e.textContent);
        const tick = () => new Promise(r => setTimeout(r, 0));
        """;

    private static JsonElement? Run(string body)
    {
        var triage = new Uri(WwwrootFiles.FullPath("js/taskedit-triage.js")).AbsoluteUri;
        var panel = new Uri(WwwrootFiles.FullPath("js/taskedit-panel.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst m = await import('{triage}'); const p = await import('{panel}');\n{body}";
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

    private static string Json(JsonElement? r) => r!.Value.GetRawText();

    private const string Setup = """
        const now = new Date().toISOString();
        const old = new Date(Date.now() - 3600e3 * 5).toISOString();
        const verdict = (v, extra = {}) => ({ verdict: v, risk: 'low', reasons: ['Small scope', 'Has tests'], triagedAt: old, ...extra });
        const btn = (el, c) => cls(el, c)[0];
        """;

    [Fact]
    public void Verdict_pill_uses_ok_for_agent_ready_and_warn_for_needs_human()
    {
        var r = Run(Setup + """
            const a = m.TriageCard({ triage: verdict('agent-ready') });
            const b = m.TriageCard({ triage: verdict('needs-human') });
            console.log(JSON.stringify([cls(a, 'te-verdict')[0].className, texts(a, 'te-verdict'), cls(b, 'te-verdict')[0].className]));
            """);
        if (r is null) return;
        Assert.Equal("""["chip te-verdict ok",["agent-ready"],"chip te-verdict warn"]""", Json(r));
    }

    [Fact]
    public void Shows_risk_reasons_and_triaged_time()
    {
        var r = Run(Setup + """
            const el = m.TriageCard({ triage: verdict('agent-ready', { risk: 'medium' }) });
            console.log(JSON.stringify([texts(el, 'te-risk'), all(el).filter(e => e.tagName === 'li').map(e => e.textContent), texts(el, 'te-triaged-at')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["risk: medium"],["Small scope","Has tests"],["triaged 5 h ago"]]""", Json(r));
    }

    [Fact]
    public void Stale_triage_shows_the_banner_and_the_dot_and_has_no_run_buttons()
    {
        var r = Run(Setup + """
            let dotStates = [];
            const el = m.TriageCard({ triage: verdict('agent-ready'), textChangedAt: now, onStale: s => dotStates.push(s) });
            console.log(JSON.stringify([texts(el, 'te-stale'), dotStates, all(el).filter(e => e.tagName === 'button').length]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Triage is stale"],[true],0]""", Json(r));
    }

    [Fact]
    public void Fresh_triage_has_no_banner_no_dot_and_no_buttons_in_any_state()
    {
        var r = Run(Setup + """
            const fresh = m.TriageCard({ triage: verdict('agent-ready'), textChangedAt: new Date(Date.now() - 86400e3).toISOString() });
            const none = m.TriageCard({});
            const panel = p.sidePanel({ triage: { triage: verdict('agent-ready') } });
            const stale = p.sidePanel({ triage: { triage: verdict('agent-ready'), textChangedAt: now } });
            const dot = pnl => cls(pnl.sections.Triage, 'te-dot')[0].hidden;
            const buttons = el => all(el).filter(e => e.tagName === 'button').length;
            console.log(JSON.stringify([cls(fresh, 'te-stale').length, buttons(fresh), buttons(none), dot(panel), dot(stale)]));
            """);
        if (r is null) return;
        Assert.Equal("""[0,0,0,true,false]""", Json(r));
    }
}
