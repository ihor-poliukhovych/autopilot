using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Accessibility of the task edit page (step 15): focus order, aria-expanded, role=alert, Ctrl+S and the colour contrast
/// of the page's token pairs in both themes. JS runs in Node on a tiny fake DOM; the contrast is computed from app.css.
/// </summary>
public sealed class TaskEditA11yTests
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
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          find(part) { if (this.attrs['data-part'] === part) return this; for (const c of this.children) { const r = c.find?.(part); if (r) return r; } return null; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const tick = () => new Promise(r => setTimeout(r, 0));
        const els = n => [n, ...(n.children || []).filter(c => c.attrs).flatMap(els)];
        const mkStore = () => S.createChangeStore({
          title: { label: 'Title', value: 'Sample task' }, text: { label: 'Text', value: 'Sample text' }, labels: { label: 'Labels', value: ['ui'] },
          paths: { label: 'Paths', value: ['src/Sample/**'] }, parent: { label: 'Parent', value: 4 } });
        const typeTitle = (p, v) => { const t = p.header.find('te-title'); t.value = v; t.fire('input'); };
        """;

    private static JsonElement? Run(string body)
    {
        string Uri(string f) => new Uri(WwwrootFiles.FullPath("js/" + f)).AbsoluteUri;
        var script = FakeDom.Replace("const tick", $"const S = await import('{Uri("taskedit-store.js")}'); const T = await import('{Uri("taskedit.js")}');\nconst tick") + "\n" + body;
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
    public void Focus_order_is_header_text_side_panel_then_tabs_and_no_tabindex_is_positive()
    {
        var r = Run("const p = T.renderShell(7, { store: mkStore() }); const all = els(p);"
            + " const at = c => all.findIndex(e => e.className.split(' ').includes(c));"
            + " const editor = all.indexOf(p.editor.textarea); const side = at('te-side');"
            + " const positive = all.filter(e => Number(e.attrs.tabindex) > 0).length;"
            + " console.log(JSON.stringify([at('te-header') < at('te-text'), at('te-text') < editor, editor < side, side < at('te-strip'), at('te-header') >= 0, positive]));");
        if (r is null) return;
        Assert.Equal("[true,true,true,true,true,0]", r.Value.GetRawText());
    }

    [Fact]
    public void Section_headers_on_desktop_and_phone_carry_aria_expanded_that_follows_the_open_state()
    {
        var r = Run("const check = sections => sections.map(s => { const head = s.children[0]; const body = s.children[1];"
            + " const a = [head.getAttribute('aria-expanded'), body.hidden]; return a; });"
            + " const ok = list => list.every(([x, hidden]) => (x === 'true') === !hidden);"
            + " const d = T.renderShell(7, { store: mkStore() }); const ds = Object.values(d.panel.sections);"
            + " const before = ok(check(ds)); for (const s of ds) await s.children[0].click(); const opened = check(ds); const afterOpen = ok(opened);"
            + " await ds[0].children[0].click(); const afterClose = ok(check(ds));"
            + " const ph = T.renderShell(7, { phone: true, store: mkStore() });"
            + " const ps = ph.find('te-accordion').children.concat(ph.find('te-accordion-2').children); const pBefore = ok(check(ps));"
            + " for (const s of ps) await s.children[0].click(); const pOpen = check(ps); const pAfter = ok(pOpen);"
            + " console.log(JSON.stringify([ds.length, before, afterOpen, afterClose, ps.length, pBefore, pAfter, ps.every(s => s.children[0].getAttribute('aria-expanded') !== null),"
            + " ph.find('te-sheet-layer').hidden]));");
        if (r is null) return;
        Assert.Equal("[5,true,true,true,8,true,true,true,true]", r.Value.GetRawText());
    }

    [Fact]
    public void Errors_on_the_page_render_with_role_alert()
    {
        var r = Run("const save = async () => { throw new Error('Sample failure'); };"
            + " const p = T.renderShell(7, { store: mkStore(), actions: { save } });"
            + " typeTitle(p, 'Changed'); await p.header.find('te-save').click();"
            + " const n = T.renderShell(null, { isNew: true, actions: { create: async () => { throw new Error('Triage failed'); } } }); typeTitle(n, 'New one'); await n.header.find('te-save').click();"
            + " const b = p.find('te-banner'); const e = n.header.find('te-error');"
            + " console.log(JSON.stringify([b.getAttribute('role'), b.hidden, b.find('te-banner-text').textContent, e.getAttribute('role'), e.hidden, e.textContent]));");
        if (r is null) return;
        Assert.Equal("[\"alert\",false,\"Sample failure\",\"alert\",false,\"Triage failed\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Ctrl_S_and_Cmd_S_prevent_the_default_and_save_once_only_when_there_is_something_to_save()
    {
        var r = Run("let calls = 0; const mk = o => T.renderShell(7, { store: mkStore(), ...o, actions: { save: async () => { calls++; return { version: 2 }; } } });"
            + " let prevented = 0; const key = (p, ev) => { p.fire('keydown', { preventDefault: () => { prevented++; }, ...ev }); return tick(); };"
            + " const clean = mk(); await key(clean, { key: 's', ctrlKey: true }); const cleanCalls = calls;"
            + " const ctrl = mk(); typeTitle(ctrl, 'Changed'); await key(ctrl, { key: 's', ctrlKey: true }); const ctrlCalls = calls;"
            + " const cmd = mk(); typeTitle(cmd, 'Changed'); await key(cmd, { key: 'S', metaKey: true }); const cmdCalls = calls;"
            + " const plain = mk(); typeTitle(plain, 'Changed'); await key(plain, { key: 's' }); const plainCalls = calls;"
            + " const ro = mk({ readOnly: true }); await key(ro, { key: 's', ctrlKey: true });"
            + " console.log(JSON.stringify([cleanCalls, ctrlCalls, cmdCalls, plainCalls, calls, prevented]));");
        if (r is null) return;
        // Clean page: no save. Ctrl and Cmd with edits: one save each. Plain 's': no save, no preventDefault. Read only, unchanged: no save.
        Assert.Equal("[0,1,2,2,2,4]", r.Value.GetRawText());
    }

    // ---- contrast ----

    private static string Css() => File.ReadAllText(WwwrootFiles.FullPath("app.css")).Replace("\r\n", "\n");

    private static (string Light, string AutoDark, string ForcedDark) Blocks()
    {
        var css = Css();
        var light = Regex.Match(css, @"^:root\s*\{(.*?)\n\}", RegexOptions.Singleline | RegexOptions.Multiline).Groups[1].Value;
        var auto = Regex.Match(css, @"@media \(prefers-color-scheme: dark\)\s*\{\s*:root:not\(\[data-theme=""light""\]\)\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        var forced = Regex.Match(css, @":root\[data-theme=""dark""\]\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(light);
        Assert.NotEmpty(auto);
        Assert.NotEmpty(forced);
        return (light, auto, forced);
    }

    private static string Token(string block, string name)
    {
        var m = Regex.Match(block, @"(?<![\w-])" + Regex.Escape(name) + @":\s*(#[0-9a-fA-F]{6})");
        Assert.True(m.Success, "token " + name + " missing");
        return m.Groups[1].Value.ToLowerInvariant();
    }

    /// <summary>A page token (--te-edge, --te-error, --te-ok) for a theme: a hex value, or a var(--x) resolved from the theme block.</summary>
    private static string PageToken(string theme, string block, string name)
    {
        var css = Css();
        var prefix = theme switch
        {
            "light" => @"^",
            "auto-dark" => @":root:not\(\[data-theme=""light""\]\) ",
            _ => @"^:root\[data-theme=""dark""\] ",
        };
        var m = Regex.Match(css, prefix + @"\[data-part=""task-edit""\] \{([^}]*)\}", RegexOptions.Multiline);
        Assert.True(m.Success, "page tokens missing for " + theme);
        var v = Regex.Match(m.Groups[1].Value, Regex.Escape(name) + @":\s*(#[0-9a-fA-F]{6}|var\((--[\w-]+)\))");
        Assert.True(v.Success, name + " missing for " + theme);
        return v.Groups[2].Success ? Token(block, v.Groups[2].Value) : v.Groups[1].Value.ToLowerInvariant();
    }

    private static (double R, double G, double B) Rgb(string hex) =>
        (int.Parse(hex[1..3], NumberStyles.HexNumber), int.Parse(hex[3..5], NumberStyles.HexNumber), int.Parse(hex[5..7], NumberStyles.HexNumber));

    /// <summary>A colour mixed at `percent` over a background, like color-mix(in srgb, fg percent, transparent) painted on it.</summary>
    private static string Over(string fg, double percent, string bg)
    {
        var (a, b) = (Rgb(fg), Rgb(bg));
        string C(double x, double y) => ((int)Math.Round(x * percent / 100 + y * (1 - percent / 100))).ToString("X2", CultureInfo.InvariantCulture);
        return "#" + C(a.R, b.R) + C(a.G, b.G) + C(a.B, b.B);
    }

    private static double Luminance(string hex)
    {
        var (r, g, b) = Rgb(hex);
        static double C(double v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * C(r) + 0.7152 * C(g) + 0.0722 * C(b);
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("auto-dark")]
    [InlineData("forced-dark")]
    public void Task_edit_colour_pairs_meet_the_contrast_thresholds_in_each_theme(string theme)
    {
        var (light, auto, forced) = Blocks();
        var block = theme switch { "light" => light, "auto-dark" => auto, _ => forced };
        string T(string n) => Token(block, n);
        var surface = T("--surface");
        var failures = new List<string>();
        void Need(string name, string fg, string bg, double min)
        {
            var ratio = Contrast(fg, bg);
            if (ratio < min) failures.Add($"{theme}: {name} {fg} on {bg} is {ratio:F2}:1, needs {min}");
        }

        // Main and muted text on every surface the page uses.
        foreach (var bg in new[] { "--page", "--surface", "--raised" })
        {
            Need("main text on " + bg, T("--text"), T(bg), 4.5);
            Need("muted text on " + bg, T("--muted"), T(bg), 4.5);
            Need("error text on " + bg, PageToken(theme, block, "--te-error"), T(bg), 4.5);
        }
        // State pill: open (green on its tint), draft (amber text on its tint), closed (muted on --line-soft); the pill sits on the header surface.
        Need("open pill", PageToken(theme, block, "--te-ok"),Over(T("--green"), 14, surface), 4.5);
        Need("draft pill", T("--amber-text"), Over(T("--amber"), 16, surface), 4.5);
        Need("closed pill", T("--muted"), T("--line-soft"), 4.5);
        // Buttons: primary (text on --blue, and on hover), secondary (text on --raised), the unsaved note.
        Need("primary button", surface, T("--blue"), 4.5);
        Need("primary button hover", surface, T("--blue-hover"), 4.5);
        Need("secondary button", T("--text"), T("--raised"), 4.5);
        Need("unsaved note", T("--amber-text"), surface, 4.5);
        // UI parts need 3:1: the focus ring and the page's own field and button border.
        Need("focus ring", T("--blue"), surface, 3);
        var edge = PageToken(theme, block, "--te-edge");
        foreach (var bg in new[] { "--surface", "--raised", "--page" })
            Need("field and button border on " + bg, edge, T(bg), 3);

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void The_page_edge_colour_is_scoped_to_the_task_edit_page_and_used_for_fields_and_buttons()
    {
        var css = Css();
        Assert.Matches(@"\[data-part=""task-edit""\] \.te-title, [^{]*\{ border-color: var\(--te-edge\); \}", css);
        Assert.DoesNotMatch(@"^:root[^{]*\{[^}]*--te-edge", css);
        Assert.Matches(@"button:not\(\.primary\)", css);
    }
}
