using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real markdown renderer and TextEditor (js/taskedit-editor.js) in Node on a tiny fake DOM.
/// The Node tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskEditEditorTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.value = ''; this.readOnly = false; this.scrollHeight = 0; this.innerHTML = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren() { this.children = []; }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { this.fire('click'); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
          remove() {}
          focus() {}
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const cls = (el, c) => all(el).filter(e => e.className.split(' ').includes(c));
        """;

    private static JsonElement? Run(string body)
    {
        var editor = new Uri(WwwrootFiles.FullPath("js/taskedit-editor.js")).AbsoluteUri;
        var store = new Uri(WwwrootFiles.FullPath("js/taskedit-store.js")).AbsoluteUri;
        var shell = new Uri(WwwrootFiles.FullPath("js/taskedit.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst m = await import('{editor}'); const st = await import('{store}'); const sh = await import('{shell}');\n{body}";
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
    public void Renderer_applies_headings_emphasis_code_lists_and_links()
    {
        var r = Run("""
            console.log(JSON.stringify([
              m.renderMarkdown('# Title'),
              m.renderMarkdown('a **b** and *c* and `d`'),
              m.renderMarkdown('- x\n- y\n\n1. one'),
              m.renderMarkdown('```\nlet a = 1;\n```'),
              m.renderMarkdown('[ok](https://example.com/a?b=1)')]));
            """);
        if (r is null) return;
        Assert.Equal("""["<h1>Title</h1>","<p>a <strong>b</strong> and <em>c</em> and <code>d</code></p>","<ul><li>x</li><li>y</li></ul>\n<ol><li>one</li></ol>","<pre><code>let a = 1;</code></pre>","<p><a href=\"https://example.com/a?b=1\" rel=\"noopener noreferrer\" target=\"_blank\">ok</a></p>"]""", Json(r));
    }

    [Fact]
    public void Renderer_draws_a_table_with_a_separator_row_and_leaves_other_pipes_as_text()
    {
        var r = Run("""
            console.log(JSON.stringify([
              m.renderMarkdown('| A | **B** |\n|---|:-:|\n| 1 | `2` |\n| a \\| b |\n\nafter'),
              m.renderMarkdown('x | y\n---'),
              m.renderMarkdown('| <i>h</i> |\n|---|\n| c |')]));
            """);
        if (r is null) return;
        Assert.Equal("""["<table><thead><tr><th>A</th><th><strong>B</strong></th></tr></thead><tbody><tr><td>1</td><td><code>2</code></td></tr><tr><td>a | b</td><td></td></tr></tbody></table>\n<p>after</p>","<p>x | y\n---</p>","<table><thead><tr><th>&lt;i&gt;h&lt;/i&gt;</th></tr></thead><tbody><tr><td>c</td></tr></tbody></table>"]""", Json(r));
    }

    [Fact]
    public void Renderer_escapes_html_characters_first_and_markdown_inside_code_stays_literal()
    {
        var r = Run("""
            console.log(JSON.stringify([
              m.escapeHtml(`<a href="x">&'</a>`),
              m.renderMarkdown('1 < 2 & 3 > 2 "q"'),
              m.renderMarkdown('`**<b>**`'),
              m.renderMarkdown('```\n<i>*x*</i>\n```')]));
            """);
        if (r is null) return;
        Assert.Equal("""["&lt;a href=&quot;x&quot;&gt;&amp;&#39;&lt;/a&gt;","<p>1 &lt; 2 &amp; 3 &gt; 2 &quot;q&quot;</p>","<p><code>**&lt;b&gt;**</code></p>","<pre><code>&lt;i&gt;*x*&lt;/i&gt;</code></pre>"]""", Json(r));
    }

    [Fact]
    public void Script_tags_event_handlers_and_javascript_links_never_become_live_html()
    {
        var r = Run("""
            const bad = [
              '<script>alert(1)</script>',
              '<img src=x onerror=alert(1)>',
              '[x](javascript:alert(1))',
              '[x](JaVaScRiPt:alert(1))',
              '[x](data:text/html;base64,AAAA)',
              '[x](java&#115;cript:alert(1))',
              '[x](https://a.com/"onmouseover="alert(1))',
              '```\n</code></pre><script>alert(1)</script>\n```',
              '# <script>x</script>'];
            const outs = bad.map(m.renderMarkdown);
            const tags = outs.map(o => [...o.matchAll(/<\/?([a-z0-9]+)/g)].map(x => x[1]));
            const hrefs = outs.flatMap(o => [...o.matchAll(/href="([^"]*)"/g)].map(x => x[1]));
            console.log(JSON.stringify([
              outs.some(o => /<script|<img/i.test(o)),
              hrefs,
              tags.flat().filter(t => !['p', 'pre', 'code', 'h1', 'a', 'strong', 'em', 'ul', 'ol', 'li'].includes(t))]));
            """);
        if (r is null) return;
        Assert.Equal("""[false,["https://a.com/&quot;onmouseover=&quot;alert(1"],[]]""", Json(r));
    }

    [Fact]
    public void Textarea_is_mono_28_rows_without_helper_bar_and_grows_with_its_text()
    {
        var r = Run("""
            const e = m.TextEditor({ store: st.createChangeStore({ text: { value: 'hi' } }) });
            const ta = e.textarea;
            ta.scrollHeight = 900; ta.value = 'a\nb'; ta.fire('input');
            console.log(JSON.stringify([ta.tagName, ta.attrs.rows, ta.className.includes('mono'), ta.style.height, ta.value,
              cls(e, 'te-helper').length, cls(e, 'te-mode').length]));
            """);
        if (r is null) return;
        Assert.Equal("""["textarea","28",true,"902px","a\nb",0,2]""", Json(r));
    }

    [Fact]
    public void Textarea_grows_again_after_it_is_mounted_so_saved_long_text_is_not_clipped()
    {
        var r = Run("""
            const queue = [];
            globalThis.requestAnimationFrame = f => queue.push(f);
            const e = m.TextEditor({ store: st.createChangeStore({ text: { value: 'long saved text' } }) });
            const before = e.textarea.style.height;
            e.textarea.scrollHeight = 1200;
            queue.forEach(f => f());
            console.log(JSON.stringify([before, e.textarea.style.height, queue.length]));
            """);
        if (r is null) return;
        Assert.Equal("""["auto","1202px",1]""", Json(r));
    }

    [Fact]
    public void Emphasis_markers_inside_link_urls_do_not_change_the_href_but_the_label_still_works()
    {
        var r = Run("""
            console.log(JSON.stringify([
              m.renderMarkdown('[x](https://a.com/_foo_)'),
              m.renderMarkdown('[x](https://a.com/**b**)'),
              m.renderMarkdown('[**bold** label](https://a.com/a_b_c)')]));
            """);
        if (r is null) return;
        Assert.Equal("""["<p><a href=\"https://a.com/_foo_\" rel=\"noopener noreferrer\" target=\"_blank\">x</a></p>","<p><a href=\"https://a.com/**b**\" rel=\"noopener noreferrer\" target=\"_blank\">x</a></p>","<p><a href=\"https://a.com/a_b_c\" rel=\"noopener noreferrer\" target=\"_blank\"><strong>bold</strong> label</a></p>"]""", Json(r));
    }

    [Fact]
    public void NUL_characters_in_the_input_cannot_forge_placeholders()
    {
        var r = Run("""
            console.log(JSON.stringify([
              m.renderMarkdown('\u00005\u0000'),
              m.renderMarkdown('`a` \u00000\u0000 `b`')]));
            """);
        if (r is null) return;
        Assert.Equal("""["<p>5</p>","<p><code>a</code> 0 <code>b</code></p>"]""", Json(r));
    }

    [Fact]
    public void Write_Preview_switch_toggles_views_and_keeps_the_text()
    {
        var r = Run("""
            const e = m.TextEditor({ store: st.createChangeStore({ text: { value: '# Hi **there**' } }) });
            const buttons = cls(e, 'te-mode');
            const start = [e.textarea.hidden, e.preview.hidden];
            buttons[1].click();
            const inPreview = [e.textarea.hidden, e.preview.hidden, e.preview.innerHTML, e.getMode()];
            buttons[0].click();
            console.log(JSON.stringify([start, inPreview, e.textarea.hidden, e.preview.hidden, e.textarea.value]));
            """);
        if (r is null) return;
        Assert.Equal("""[[false,true],[true,false,"<h1>Hi <strong>there</strong></h1>","preview"],false,true,"# Hi **there**"]""", Json(r));
    }

    [Fact]
    public void Typing_updates_the_text_entry_of_the_change_store_and_Discard_restores_it()
    {
        var r = Run("""
            const store = st.createChangeStore({ text: { label: 'Text', value: 'old' } });
            const e = m.TextEditor({ store });
            e.textarea.value = 'new'; e.textarea.fire('input');
            const dirty = [store.get('text'), store.isDirty(), store.changedLabels()];
            store.discard();
            console.log(JSON.stringify([dirty, e.textarea.value, store.isDirty()]));
            """);
        if (r is null) return;
        Assert.Equal("""[["new",true,["Text"]],"old",false]""", Json(r));
    }

    [Fact]
    public void Read_only_mode_locks_the_textarea_but_the_preview_still_works()
    {
        var r = Run("""
            const store = st.createChangeStore({ text: { value: '**bold**' } });
            const e = m.TextEditor({ store, readOnly: true });
            e.textarea.value = 'hacked'; e.textarea.fire('input');
            cls(e, 'te-mode')[1].click();
            console.log(JSON.stringify([e.textarea.readOnly, e.textarea.attrs.readonly, store.get('text'), store.isDirty(), e.preview.innerHTML]));
            """);
        if (r is null) return;
        Assert.Equal("""[true,"","**bold**",false,"<p><strong>bold</strong></p>"]""", Json(r));
    }

    [Fact]
    public void The_shell_mounts_the_editor_in_the_te_text_region()
    {
        var r = Run("""
            const store = st.createChangeStore({ title: { value: 'T' }, text: { value: 'body' } });
            const page = sh.renderShell(5, { store });
            const region = all(page).find(e => e.attrs['data-part'] === 'te-text');
            console.log(JSON.stringify([cls(region, 'te-textarea').length, cls(region, 'te-textarea')[0].value]));
            """);
        if (r is null) return;
        Assert.Equal("""[1,"body"]""", Json(r));
    }

    [Fact]
    public void Editor_css_is_mono_13px_28_rows_and_uses_tokens_only()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-textarea\s*\{[^}]*font-family: var\(--mono\); font-size: 13px;[^}]*min-height: calc\(28 \*", css);
        Assert.Matches(@"\.te-textarea\s*\{[^}]*overflow: hidden", css);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"\.te-(textarea|preview|mode)[\w-]*[^{]*\{[^}]*#[0-9a-fA-F]{3,6}"), css);
    }
}
