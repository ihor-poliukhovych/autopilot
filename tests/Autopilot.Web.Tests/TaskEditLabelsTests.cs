using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real label chips (js/taskedit-labels.js) in Node on a tiny fake DOM. The Node tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskEditLabelsTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.value = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren() { this.children = []; }
          focus() { globalThis.focused = this; }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { this.fire('click'); }
          key(k) { this.fire('keydown', { key: k }); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const cls = (el, c) => all(el).filter(e => e.className.split(' ').includes(c));
        const texts = (el, c) => cls(el, c).map(e => e.textContent);
        """;

    private static JsonElement? Run(string body)
    {
        var labels = new Uri(WwwrootFiles.FullPath("js/taskedit-labels.js")).AbsoluteUri;
        var panel = new Uri(WwwrootFiles.FullPath("js/taskedit-panel.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst m = await import('{labels}'); const p = await import('{panel}');\n{body}";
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

    private const string Setup = "let calls = []; const mk = (l, o) => m.LabelChips(l, x => calls.push(x), o);\n"
        + "const input = el => cls(el, 'te-label-input')[0]; const addBtn = el => cls(el, 'te-label-add')[0];\n"
        + "const sugg = (el, t) => cls(el, 'te-suggest-chip').find(b => b.textContent.includes(t));\n";

    [Fact]
    public void Renders_one_chip_per_label_and_remove_reports_the_rest()
    {
        var r = Run(Setup + "const el = mk(['ui', 'pool']); const before = texts(el, 'te-chip-text'); cls(el, 'te-chip-x')[0].click();"
            + "console.log(JSON.stringify([before, calls, texts(el, 'te-chip-text')]));");
        if (r is null) return;
        Assert.Equal("""[["ui","pool"],[["pool"]],["pool"]]""", Json(r));
    }

    [Fact]
    public void Add_button_and_Enter_append_a_trimmed_label_and_clear_the_input()
    {
        var r = Run(Setup + "const el = mk(['ui']); input(el).value = '  needs-human '; addBtn(el).click();"
            + "const a = [input(el).value, texts(el, 'te-chip-text')]; input(el).value = 'x'; input(el).key('Enter');"
            + "console.log(JSON.stringify([a, input(el).value, calls]));");
        if (r is null) return;
        Assert.Equal("""[["",["ui","needs-human"]],"",[["ui","needs-human"],["ui","needs-human","x"]]]""", Json(r));
    }

    [Fact]
    public void Empty_and_duplicate_labels_are_not_added()
    {
        var r = Run(Setup + "const el = mk(['ui']); input(el).value = '   '; addBtn(el).click(); input(el).value = 'ui'; input(el).key('Enter');"
            + "console.log(JSON.stringify([calls, texts(el, 'te-chip-text')]));");
        if (r is null) return;
        Assert.Equal("""[[],["ui"]]""", Json(r));
    }

    [Fact]
    public void Esc_in_the_add_input_clears_it_and_changes_nothing()
    {
        var r = Run(Setup + "const el = mk(['ui']); input(el).value = 'half'; input(el).key('Escape');"
            + "console.log(JSON.stringify([input(el).value, calls, texts(el, 'te-chip-text')]));");
        if (r is null) return;
        Assert.Equal("""["",[],["ui"]]""", Json(r));
    }

    [Fact]
    public void Suggestions_are_dashed_chips_with_a_plus_and_hide_when_the_label_is_present()
    {
        var r = Run(Setup + "const a = mk([]); const b = mk(['ui', 'depends-on:5']);"
            + "console.log(JSON.stringify([texts(a, 'te-suggest-chip'), texts(b, 'te-suggest-chip')]));");
        if (r is null) return;
        Assert.Equal("""[["+ ui","+ pool","+ depends-on:<id>","+ slice-of-N","+ needs-human"],["+ pool","+ slice-of-N","+ needs-human"]]""", Json(r));
    }

    [Fact]
    public void Clicking_ui_pool_or_needs_human_adds_that_label()
    {
        var r = Run(Setup + "const el = mk([]); sugg(el, 'ui').click(); sugg(el, 'pool').click(); sugg(el, 'needs-human').click();"
            + "console.log(JSON.stringify([calls[2], texts(el, 'te-suggest-chip')]));");
        if (r is null) return;
        Assert.Equal("""[["ui","pool","needs-human"],["+ depends-on:<id>","+ slice-of-N"]]""", Json(r));
    }

    [Fact]
    public void Placeholder_chips_enter_edit_mode_Enter_adds_and_Esc_cancels()
    {
        var r = Run(Setup + "const el = mk([]); sugg(el, 'depends-on').click(); const typed = cls(el, 'te-suggest-input')[0]; const inMode = !!typed;"
            + "typed.value = '371'; typed.key('Enter'); sugg(el, 'slice-of').click(); const t2 = cls(el, 'te-suggest-input')[0]; t2.value = '3'; t2.key('Escape');"
            + "const afterEsc = [cls(el, 'te-suggest-input').length, calls.length]; sugg(el, 'slice-of').click(); const t3 = cls(el, 'te-suggest-input')[0]; t3.value = '3'; t3.key('Enter');"
            + "console.log(JSON.stringify([inMode, afterEsc, calls]));");
        if (r is null) return;
        Assert.Equal("""[true,[0,1],[["depends-on:371"],["depends-on:371","slice-of-3"]]]""", Json(r));
    }

    [Fact]
    public void Read_only_chips_have_no_remove_buttons_input_or_suggestions()
    {
        var r = Run(Setup + "const el = mk(['ui', 'depends-on:1'], { readOnly: true });"
            + "console.log(JSON.stringify([texts(el, 'te-chip-text'), cls(el, 'te-chip-x').length, all(el).filter(e => e.tagName === 'input' || e.tagName === 'button').length, cls(el, 'te-suggest-chip').length]));");
        if (r is null) return;
        Assert.Equal("""[["ui","depends-on:1"],0,0,0]""", Json(r));
    }

    [Fact]
    public void Parse_and_write_the_Labels_line()
    {
        var r = Run("""
            const t = 'Do a thing\nLabels: ui, low-priority , ui\nmore';
            console.log(JSON.stringify([
              m.parseLabelsLine(t), m.parseLabelsLine('no line'),
              m.writeLabelsLine(t, ['a', 'b']),
              m.writeLabelsLine('# Title\nbody', ['ui']),
              m.writeLabelsLine('body', ['ui']),
              m.writeLabelsLine(t, []),
              m.writeLabelsLine('body', [])]));
            """);
        if (r is null) return;
        Assert.Equal("""[["ui","low-priority"],[],"Do a thing\nLabels: a, b\nmore","# Title\n\nLabels: ui\nbody","Labels: ui\n\nbody","Do a thing\nmore","body"]""", Json(r));
    }

    [Fact]
    public void Chips_and_text_stay_in_sync_both_ways_without_a_loop()
    {
        var r = Run("""
            let text = '# T\nLabels: ui';
            let writes = 0;
            const chips = m.LabelChips(m.parseLabelsLine(text), list => { writes++; text = m.writeLabelsLine(text, list); });
            const sugg = t => cls(chips, 'te-suggest-chip').find(b => b.textContent.includes(t));
            sugg('pool').click();                       // chips -> text
            const afterChip = text;
            text = text.replace('Labels: ui, pool', 'Labels: pool, needs-human'); // text -> chips
            chips.setLabels(m.parseLabelsLine(text));
            console.log(JSON.stringify([afterChip, texts(chips, 'te-chip-text'), writes, text]));
            """);
        if (r is null) return;
        Assert.Equal("""["# T\nLabels: ui, pool",["pool","needs-human"],1,"# T\nLabels: pool, needs-human"]""", Json(r));
    }

    [Fact]
    public void The_side_panel_fills_only_the_Labels_body_when_labels_are_supplied()
    {
        var r = Run("""
            const el = p.sidePanel({ labels: ['ui'], onLabels: () => {}, readOnly: true });
            const bare = p.sidePanel();
            console.log(JSON.stringify([el.children.map(c => c.body.children.length), texts(el, 'te-chip-text'), bare.children.map(c => c.body.children.length)]));
            """);
        if (r is null) return;
        Assert.Equal("""[[1,0,0,0,0],["ui"],[0,0,0,0,0]]""", Json(r));
    }

    [Fact]
    public void Label_css_uses_tokens_only_has_dashed_suggestions_and_44px_phone_targets()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-suggest-chip\s*\{[^}]*border: 1px dashed var\(--border-strong\)", css);
        Assert.Matches(@"@media \(max-width: 640px\)\s*\{\s*\.te-chip, \.te-suggest-chip\s*\{\s*min-height: var\(--h-touch\)", css);
        Assert.DoesNotMatch(new Regex(@"\.te-(chip|suggest|label)[\w-]*[^{]*\{[^}]*#[0-9a-fA-F]{3,6}"), css);
    }
}
