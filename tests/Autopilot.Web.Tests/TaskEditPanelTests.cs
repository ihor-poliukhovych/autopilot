using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real Section component and side panel shell (js/taskedit-section.js, js/taskedit-panel.js) in Node
/// on a tiny fake DOM. The Node tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskEditPanelTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          click() { for (const f of this.listeners.click || []) f({}); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        """;

    private static JsonElement? Run(string body)
    {
        var section = new Uri(WwwrootFiles.FullPath("js/taskedit-section.js")).AbsoluteUri;
        var panel = new Uri(WwwrootFiles.FullPath("js/taskedit-panel.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst s = await import('{section}'); const p = await import('{panel}');\n{body}";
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

    private const string Pick = "const head = el => el.children[0]; const dot = el => head(el).children[2];\n";

    [Fact]
    public void Header_is_a_button_with_label_summary_chevron_and_aria_expanded()
    {
        var r = Run(Pick + "const el = s.section({ label: 'Labels', summary: '2 labels' }); const b = head(el);"
            + "console.log(JSON.stringify([b.tagName, b.getAttribute('type'), b.getAttribute('aria-expanded'), b.children[0].textContent, b.children[1].textContent, b.children[3].className]));");
        if (r is null) return;
        Assert.Equal(["button", "button", "false", "Labels", "2 labels", "te-chevron"], r.Value.EnumerateArray().Select(e => e.GetString()!));
    }

    [Fact]
    public void Clicking_the_header_toggles_aria_expanded_and_the_body()
    {
        var r = Run(Pick + "const el = s.section({ label: 'Paths' }); const b = head(el); const body = el.body; const seen = [[b.getAttribute('aria-expanded'), body.hidden]];"
            + "b.click(); seen.push([b.getAttribute('aria-expanded'), body.hidden]); b.click(); seen.push([b.getAttribute('aria-expanded'), body.hidden]);"
            + "console.log(JSON.stringify(seen));");
        if (r is null) return;
        Assert.Equal("false:True,true:False,false:True", string.Join(",", r.Value.EnumerateArray().Select(e => e[0].GetString() + ":" + e[1].GetBoolean())));
    }

    [Fact]
    public void The_amber_dot_shows_only_when_the_section_is_changed()
    {
        var r = Run(Pick + "const a = s.section({ label: 'A' }); const c = s.section({ label: 'C', changed: true }); const seen = [dot(a).hidden, dot(c).hidden];"
            + "a.setChanged(true); seen.push(dot(a).hidden); c.setChanged(false); seen.push(dot(c).hidden); console.log(JSON.stringify(seen));");
        if (r is null) return;
        Assert.Equal("True,False,False,True", string.Join(",", r.Value.EnumerateArray().Select(e => e.GetBoolean())));
    }

    [Fact]
    public void The_side_panel_has_the_five_sections_in_order_with_empty_bodies()
    {
        var r = Run("const el = p.sidePanel(); console.log(JSON.stringify([el.children.map(c => c.children[0].children[0].textContent), el.children.map(c => c.body.children.length)]));");
        if (r is null) return;
        Assert.Equal(["Labels", "Paths", "Parent group", "Triage", "Pool"], r.Value[0].EnumerateArray().Select(e => e.GetString()!));
        Assert.All(r.Value[1].EnumerateArray(), n => Assert.Equal(0, n.GetInt32()));
    }

    [Fact]
    public void The_panel_is_360px_wide_stacks_below_900px_and_the_header_is_32px()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-panel\s*\{[^}]*width: 360px", css);
        Assert.Matches(@"\.te-head\s*\{[^}]*height: 32px", css);
        Assert.Matches(@"@media \(max-width: 900px\)\s*\{\s*\.te-panel\s*\{\s*width: 100%", css);
        Assert.Matches(@"\.te-label\s*\{[^}]*text-transform: uppercase", css);
        Assert.Matches(@"\.te-dot\s*\{[^}]*background: var\(--amber-text\)", css);
        Assert.DoesNotMatch(new Regex(@"\.te-[\w-]+[^{]*\{[^}]*#[0-9a-fA-F]{3,6}"), css);
    }
}
