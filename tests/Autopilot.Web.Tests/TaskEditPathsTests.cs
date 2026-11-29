using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real path chips and parent select (js/taskedit-paths.js, js/taskedit-parent.js) in Node on a tiny fake DOM.
/// The Node tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskEditPathsTests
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
          focus() {}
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
        var paths = new Uri(WwwrootFiles.FullPath("js/taskedit-paths.js")).AbsoluteUri;
        var parent = new Uri(WwwrootFiles.FullPath("js/taskedit-parent.js")).AbsoluteUri;
        var panel = new Uri(WwwrootFiles.FullPath("js/taskedit-panel.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst m = await import('{paths}'); const pa = await import('{parent}'); const p = await import('{panel}');\n{body}";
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

    private const string Setup = "let calls = []; const mk = l => m.PathChips(l, x => calls.push(x));\n"
        + "const input = el => cls(el, 'te-path-input')[0]; const addBtn = el => cls(el, 'te-path-add')[0];\n";

    [Fact]
    public void Renders_one_mono_chip_per_path_and_remove_reports_the_rest()
    {
        var r = Run(Setup + "const el = mk(['src/a/**', 'tests/**']); const before = texts(el, 'te-path-text'); cls(el, 'te-path-x')[0].click();"
            + "console.log(JSON.stringify([before, calls, texts(el, 'te-path-text'), cls(el, 'te-path-chip').length]));");
        if (r is null) return;
        Assert.Equal("""[["src/a/**","tests/**"],[["tests/**"]],["tests/**"],1]""", Json(r));
    }

    [Fact]
    public void Enter_comma_and_Add_append_trimmed_paths_and_clear_the_input()
    {
        var r = Run(Setup + "const el = mk(['a']); input(el).value = '  b/** '; input(el).key('Enter');"
            + "input(el).value = 'c/*.cs'; input(el).key(','); input(el).value = 'd'; addBtn(el).click();"
            + "console.log(JSON.stringify([calls[calls.length - 1], input(el).value, texts(el, 'te-path-text')]));");
        if (r is null) return;
        Assert.Equal("""[["a","b/**","c/*.cs","d"],"",["a","b/**","c/*.cs","d"]]""", Json(r));
    }

    [Fact]
    public void Empty_and_duplicate_paths_are_ignored()
    {
        var r = Run(Setup + "const el = mk(['a']); input(el).value = '   '; input(el).key('Enter'); input(el).value = ' a '; input(el).key('Enter');"
            + "input(el).value = 'x, x, '; input(el).key('Enter');"
            + "console.log(JSON.stringify([calls, texts(el, 'te-path-text')]));");
        if (r is null) return;
        Assert.Equal("""[[["a","x"]],["a","x"]]""", Json(r));
    }

    [Fact]
    public void Parse_and_write_the_Paths_line()
    {
        var r = Run("""
            const t = 'Do a thing\nPaths: src/a/**, `tests/**` ; src/a/** \nmore';
            console.log(JSON.stringify([
              m.parsePathsLine(t), m.parsePathsLine('none'),
              m.writePathsLine(t, ['x', 'y']),
              m.writePathsLine(t, []),
              m.writePathsLine('body\n', ['x']),
              m.writePathsLine('', ['x']),
              m.writePathsLine('body', [])]));
            """);
        if (r is null) return;
        Assert.Equal("""[["src/a/**","tests/**"],[],"Do a thing\nPaths: x, y\nmore","Do a thing\nmore","body\n\nPaths: x","Paths: x","body"]""", Json(r));
    }

    [Fact]
    public void Chips_and_the_Paths_line_stay_in_sync_both_ways_without_a_loop()
    {
        var r = Run("""
            let text = '# T\nPaths: src/a/**';
            let writes = 0;
            const chips = m.PathChips(m.parsePathsLine(text), list => { writes++; text = m.writePathsLine(text, list); });
            const inp = cls(chips, 'te-path-input')[0];
            inp.value = 'tests/**'; inp.key('Enter');                    // chips -> text
            const afterChip = text;
            text = text.replace('Paths: src/a/**, tests/**', 'Paths: docs/**');  // text -> chips
            chips.setPaths(m.parsePathsLine(text));
            console.log(JSON.stringify([afterChip, texts(chips, 'te-path-text'), writes, text]));
            """);
        if (r is null) return;
        Assert.Equal("""["# T\nPaths: src/a/**, tests/**",["docs/**"],1,"# T\nPaths: docs/**"]""", Json(r));
    }

    [Fact]
    public void The_side_panel_mounts_path_chips_in_Paths_and_they_stay_editable_when_read_only()
    {
        var r = Run("""
            const el = p.sidePanel({ labels: ['ui'], readOnly: true, paths: ['a/**'], onPaths: () => {} });
            console.log(JSON.stringify([el.children.map(c => c.body.children.length), texts(el.sections.Paths.body, 'te-path-text'), cls(el.sections.Paths.body, 'te-path-input').length]));
            """);
        if (r is null) return;
        Assert.Equal("""[[1,1,0,0,0],["a/**"],1]""", Json(r));
    }

    private const string Groups = "const groups = [{ id: 1, title: 'Billing', path: 'Root / Billing' }, { id: 2, title: 'Web', path: 'Root / Web' }];\n"
        + "let posts = []; const post = async (url, body) => { posts.push([url, body]); };\n"
        + "const mkp = pid => pa.ParentSelect({ groups, parentId: pid, projectKey: 'my proj', taskId: 7, post, notify: () => {} });\n";

    [Fact]
    public void Parent_select_lists_groups_with_path_and_preselects_the_current_parent()
    {
        var r = Run(Setup + Groups
            + "const el = mkp(2); console.log(JSON.stringify([el.select.children.map(o => o.textContent), el.select.value, el.moveButton.disabled]));");
        if (r is null) return;
        Assert.Equal("""[["No group","#1 Billing (Root / Billing)","#2 Web (Root / Web)"],"2",true]""", Json(r));
    }

    [Fact]
    public void Move_is_enabled_on_change_posts_the_parent_id_and_disables_again()
    {
        var r = Run(Setup + Groups + """
            const el = mkp(2);
            el.select.value = '1'; el.select.fire('change');
            const enabled = !el.moveButton.disabled;
            el.moveButton.click(); await new Promise(r => setTimeout(r, 0));
            console.log(JSON.stringify([enabled, posts, el.moveButton.disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[true,[["/projects/my%20proj/tasks/7/parent",{"parentId":1}]],true]""", Json(r));
    }

    [Fact]
    public void Move_does_nothing_when_the_selection_has_not_changed()
    {
        var r = Run(Setup + Groups + """
            const el = mkp(2);
            el.moveButton.click(); await el.move();
            el.select.value = '1'; el.select.fire('change'); el.select.value = '2'; el.select.fire('change');
            console.log(JSON.stringify([posts.length, el.moveButton.disabled]));
            """);
        if (r is null) return;
        Assert.Equal("[0,true]", Json(r));
    }

    [Fact]
    public void A_failed_move_keeps_Move_enabled_and_reports_the_error()
    {
        var r = Run(Setup + """
            const groups = [{ id: 1, title: 'A', path: 'A' }];
            const errs = [];
            const el = pa.ParentSelect({ groups, parentId: null, projectKey: 'k', taskId: 3, post: async () => { throw new Error('nope'); }, notify: (t, bad) => errs.push([t, !!bad]) });
            el.select.value = '1'; el.select.fire('change');
            const ok = await el.move();
            console.log(JSON.stringify([ok, errs, el.moveButton.disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[false,[["nope",true]],false]""", Json(r));
    }

    [Fact]
    public void Move_to_No_group_posts_a_null_parent_id()
    {
        var r = Run(Setup + Groups + """
            let moved = 'unset';
            const el = pa.ParentSelect({ groups, parentId: 2, projectKey: 'k', taskId: 7, post, notify: () => {}, onMoved: v => { moved = v; } });
            el.select.value = ''; el.select.fire('change');
            const enabled = !el.moveButton.disabled;
            await el.move();
            console.log(JSON.stringify([enabled, posts, moved, el.moveButton.disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[true,[["/projects/k/tasks/7/parent",{"parentId":null}]],null,true]""", Json(r));
    }

    [Fact]
    public void A_current_parent_missing_from_the_list_is_shown_and_keeps_Move_disabled()
    {
        var r = Run(Setup + Groups + """
            const el = pa.ParentSelect({ groups, parentId: 9, projectKey: 'k', taskId: 7, post, notify: () => {} });
            const before = [el.select.value, el.moveButton.disabled];
            el.select.value = '1'; el.select.fire('change');
            console.log(JSON.stringify([before, !el.moveButton.disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[["9",true],true]""", Json(r));
    }

    [Fact]
    public void The_task_and_its_descendants_are_not_move_targets()
    {
        var r = Run(Setup + """
            const groups = [{ id: 1, title: 'A', parentId: null }, { id: 7, title: 'Self', parentId: 1 }, { id: 8, title: 'Child', parentId: 7 }, { id: 9, title: 'Grand', parentId: 8 }, { id: 2, title: 'Other', parentId: 1 }];
            const el = pa.ParentSelect({ groups, parentId: 1, projectKey: 'k', taskId: 7, post: async () => {}, notify: () => {} });
            console.log(JSON.stringify(el.select.children.map(o => o.value)));
            """);
        if (r is null) return;
        Assert.Equal("""["","1","2"]""", Json(r));
    }

    [Fact]
    public void Path_and_parent_css_uses_tokens_only_and_44px_phone_targets()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-path-text, \.te-path-input\s*\{[^}]*font-family: var\(--mono\)", css);
        Assert.Matches(@"\.te-path-input, \.te-path-add, \.te-parent-select, \.te-parent-move\s*\{\s*height: var\(--h-touch\)", css);
        Assert.DoesNotMatch(new Regex(@"\.te-(path|parent)[\w-]*[^{]*\{[^}]*#[0-9a-fA-F]{3,6}"), css);
    }
}
