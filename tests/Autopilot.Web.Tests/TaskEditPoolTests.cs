using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Runs the real pool card (js/taskedit-pool.js) in Node on a tiny fake DOM. Does nothing without Node.</summary>
public sealed class TaskEditPoolTests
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
        var pool = new Uri(WwwrootFiles.FullPath("js/taskedit-pool.js")).AbsoluteUri;
        var panel = new Uri(WwwrootFiles.FullPath("js/taskedit-panel.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst m = await import('{pool}'); const p = await import('{panel}');\n{body}";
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

    [Fact]
    public void Not_in_the_pool_shows_text_and_Add_only()
    {
        var r = Run("""
            const el = m.PoolCard({ state: { inPool: false } });
            console.log(JSON.stringify([texts(el, 'te-pool-empty'), texts(el, 'te-add'), cls(el, 'te-remove').length, cls(el, 'te-unpark').length]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Not in the pool"],["Add"],0,0]""", Json(r));
    }

    [Fact]
    public void In_the_pool_shows_position_and_Remove_without_Add()
    {
        var r = Run("""
            let removed = 0;
            const el = m.PoolCard({ state: { inPool: true, position: 2, total: 5 }, onRemove: () => removed++ });
            cls(el, 'te-remove')[0].click();
            console.log(JSON.stringify([texts(el, 'te-pool-pos'), texts(el, 'te-remove'), cls(el, 'te-add').length, removed]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Position 2 of 5"],["Remove"],0,1]""", Json(r));
    }

    [Fact]
    public void Parked_shows_amber_pill_with_reason_and_Unpark()
    {
        var r = Run("""
            let n = 0;
            const el = m.PoolCard({ state: { parked: true, parkReason: 'Build failed twice' }, onUnpark: () => n++ });
            cls(el, 'te-unpark')[0].click();
            console.log(JSON.stringify([cls(el, 'te-parked')[0].className, texts(el, 'te-park-reason'), texts(el, 'te-unpark'), cls(el, 'te-add').length, n]));
            """);
        if (r is null) return;
        Assert.Equal("""["chip warn te-parked",["Build failed twice"],["Unpark"],0,1]""", Json(r));
    }

    [Fact]
    public void Last_run_link_shows_only_with_a_run_id()
    {
        var r = Run("""
            const a = m.PoolCard({ state: { inPool: false, lastRunId: 42 }, projectKey: 'demo' });
            const b = m.PoolCard({ state: { inPool: false } }, );
            console.log(JSON.stringify([cls(a, 'te-last-run').map(e => e.attrs.href), cls(b, 'te-last-run').length]));
            """);
        if (r is null) return;
        Assert.Equal("""[["#/p/demo/runs/42"],0]""", Json(r));
    }

    [Fact]
    public void Add_with_dirty_asks_Save_first_then_saves_and_adds_when_confirmed_and_does_nothing_when_declined()
    {
        var r = Run("""
            const log = []; const prompts = [];
            const mk = answer => m.PoolCard({ state: { inPool: false }, dirty: true,
              onSave: async () => { log.push('save'); }, onAdd: async () => { log.push('add'); },
              prompt: async o => { prompts.push(o.title); return answer; } });
            cls(mk(true), 'te-add')[0].click(); await tick();
            const afterYes = log.slice();
            cls(mk(false), 'te-add')[0].click(); await tick();
            console.log(JSON.stringify([prompts, afterYes, log]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Save first?","Save first?"],["save","add"],["save","add"]]""", Json(r));
    }

    [Fact]
    public void Add_without_dirty_adds_with_no_prompt()
    {
        var r = Run("""
            let added = 0, asked = 0;
            const el = m.PoolCard({ state: { inPool: false }, dirty: false, onAdd: () => added++, prompt: async () => { asked++; return true; } });
            cls(el, 'te-add')[0].click(); await tick();
            console.log(JSON.stringify([added, asked]));
            """);
        if (r is null) return;
        Assert.Equal("[1,0]", Json(r));
    }

    [Fact]
    public void SidePanel_mounts_the_pool_card_in_the_Pool_section_only_when_given()
    {
        var r = Run("""
            const withPool = p.sidePanel({ pool: { state: { inPool: true, position: 1, total: 3 } } });
            const without = p.sidePanel({});
            console.log(JSON.stringify([cls(withPool.sections.Pool, 'te-poolcard').length, cls(withPool.sections.Triage, 'te-poolcard').length, cls(without, 'te-poolcard').length]));
            """);
        if (r is null) return;
        Assert.Equal("[1,0,0]", Json(r));
    }
}
