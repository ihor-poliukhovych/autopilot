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
    public void Triage_again_on_a_saved_task_calls_onTriage_with_no_prompt()
    {
        var r = Run(Setup + """
            let triaged = 0, asked = 0;
            const el = m.TriageCard({ triage: verdict('agent-ready'), onTriage: () => { triaged++; }, prompt: async () => { asked++; return true; } });
            const b = btn(el, 'te-triage-again'); b.click(); await tick();
            console.log(JSON.stringify([b.textContent, triaged, asked]));
            """);
        if (r is null) return;
        Assert.Equal("""["Triage again",1,0]""", Json(r));
    }

    [Fact]
    public void Stale_triage_shows_banner_and_dot_disables_Add_to_pool_and_offers_Add_anyway()
    {
        var r = Run(Setup + """
            let anyway = 0, pool = 0, dotStates = [];
            const el = m.TriageCard({ triage: verdict('agent-ready'), textChangedAt: now, onAddAnyway: () => anyway++, onAddToPool: () => pool++, onStale: s => dotStates.push(s) });
            btn(el, 'te-add-pool').click(); btn(el, 'te-add-anyway').click();
            console.log(JSON.stringify([texts(el, 'te-stale'), dotStates, btn(el, 'te-add-pool').disabled, texts(el, 'te-pool-warn').length, texts(el, 'te-add-anyway'), anyway, pool]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Triage is stale"],[true],true,1,["Add anyway"],1,0]""", Json(r));
    }

    [Fact]
    public void Fresh_triage_has_no_banner_no_dot_and_Add_to_pool_is_enabled()
    {
        var r = Run(Setup + """
            let pool = 0;
            const el = m.TriageCard({ triage: verdict('agent-ready'), textChangedAt: new Date(Date.now() - 86400e3).toISOString(), onAddToPool: () => pool++ });
            btn(el, 'te-add-pool').click();
            const panel = p.sidePanel({ triage: { triage: verdict('agent-ready') } });
            const stale = p.sidePanel({ triage: { triage: verdict('agent-ready'), textChangedAt: now } });
            const dot = pnl => cls(pnl.sections.Triage, 'te-dot')[0].hidden;
            console.log(JSON.stringify([cls(el, 'te-stale').length, cls(el, 'te-add-anyway').length, btn(el, 'te-add-pool').disabled, pool, dot(panel), dot(stale)]));
            """);
        if (r is null) return;
        Assert.Equal("""[0,0,false,1,true,false]""", Json(r));
    }

    [Fact]
    public void Triage_on_unsaved_changes_asks_Save_first_and_Save_and_triage_saves_then_triages()
    {
        var r = Run(Setup + """
            const log = []; let prompts = [];
            const mk = answer => m.TriageCard({ triage: verdict('agent-ready'), dirty: true,
              onSave: async () => { log.push('save'); }, onTriage: async () => { log.push('triage'); },
              prompt: async o => { prompts.push([o.title, o.confirm, o.cancel]); return answer; } });
            const yes = mk(true); btn(yes, 'te-triage-again').click(); await tick();
            const afterYes = log.slice();
            const no = mk(false); btn(no, 'te-triage-again').click(); await tick();
            console.log(JSON.stringify([prompts[0], afterYes, log]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Save first?","Save and triage","Cancel"],["save","triage"],["save","triage"]]""", Json(r));
    }

    [Fact]
    public void Triage_controls_work_in_a_tracker_project_where_text_is_read_only()
    {
        var r = Run(Setup + """
            let n = 0;
            const el = p.sidePanel({ labels: ['ui'], readOnly: true, triage: { triage: verdict('needs-human'), onTriage: () => n++ } });
            btn(el.triageCard, 'te-triage-again').click(); await tick();
            console.log(JSON.stringify([n, btn(el.triageCard, 'te-triage-again').disabled, btn(el.triageCard, 'te-add-pool').disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[1,false,false]""", Json(r));
    }
}
