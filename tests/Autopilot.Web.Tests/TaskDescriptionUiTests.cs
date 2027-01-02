using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real js/markdown.js, js/attachments.js and js/imageviewer.js in Node on a tiny fake DOM: how a task
/// description renders as Markdown, how its images become one grid of tiles, and how the viewer behaves.
/// The tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskDescriptionUiTests
{
    private const string Setup = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.disabled = false; this.parent = null; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          removeAttribute(k) { delete this.attrs[k]; }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { for (const x of c) { if (x instanceof El) x.parent = this; this.children.push(x); } }
          remove() { if (this.parent) this.parent.children = this.parent.children.filter(c => c !== this); this.parent = null; }
          focus() { document.activeElement = this; }
          fire(t, ev = {}) { const e = { preventDefault() { this.prevented = true; }, target: this, ...ev }; for (const f of this.listeners[t] || []) f(e); return e; }
          click(ev = {}) { return this.fire('click', ev); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        const docListeners = {};
        globalThis.document = {
          createElement: t => new El(t), createTextNode: t => new Text(t), body: new El('body'), activeElement: null,
          addEventListener: (t, f) => (docListeners[t] ||= []).push(f),
          removeEventListener: (t, f) => { docListeners[t] = (docListeners[t] || []).filter(x => x !== f); },
        };
        const key = (k, extra = {}) => { const ev = { key: k, prevented: false, preventDefault() { this.prevented = true; }, ...extra }; for (const f of [...(docListeners.keydown || [])]) f(ev); return ev; };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const tags = (el, t) => all(el).filter(e => e.tagName === t);
        const N1 = '0123456789abcdef0123456789abcdef.png';
        const N2 = 'f'.repeat(32) + '.jpg';
        const render = text => m.descriptionNodes(text, 'demo')[0];
        const shape = el => el.children.map(c => c.tagName);
        """;

    private static string? Run(string body)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/attachments.js")).AbsoluteUri;
        var script = Setup + $"\nconst m = await import('{module}');\n{body}";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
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
        return JsonDocument.Parse(output).RootElement.GetRawText();
    }

    [Fact]
    public void Every_markdown_element_becomes_a_node()
    {
        var r = Run("""
            const root = render('# Title\n\nSome **bold**, *it* and `code` here.\n\n- one\n- two\n\n1. first\n2. second\n\n> quoted\n\n---\n\n```\nlet a = 1 < 2;\n```');
            console.log(JSON.stringify([shape(root), tags(root, 'strong')[0].textContent, tags(root, 'em')[0].textContent,
              tags(root, 'code').map(c => c.textContent), tags(root, 'li').length, tags(root, 'blockquote')[0].textContent,
              tags(root, 'pre')[0].textContent]));
            """);
        if (r is null) return;
        Assert.Equal("""[["h1","p","ul","ol","blockquote","hr","pre"],"bold","it",["code","let a = 1 < 2;"],4,"quoted","let a = 1 < 2;"]""", r);
    }

    [Fact]
    public void Html_stays_text_and_only_http_links_are_links()
    {
        var r = Run("""
            const root = render('<script>x</script> <b>y</b> [ok](https://example.com/a?b=1) [bad](javascript:alert(1)) [d](data:text/html,x) [rel](/tasks/1) ![remote](https://example.com/p.png) ![x](javascript:alert(1))');
            const links = tags(root, 'a');
            console.log(JSON.stringify([tags(root, 'script').length, tags(root, 'b').length, tags(root, 'img').length,
              links.map(a => a.attrs.href), links.map(a => a.attrs.rel), links.map(a => a.attrs.target),
              root.textContent.includes('<script>x</script> <b>y</b>'), root.textContent.includes('[bad](javascript:alert(1))')]));
            """);
        if (r is null) return;
        Assert.Equal("""[0,0,0,["https://example.com/a?b=1","https://example.com/p.png"],["noopener noreferrer","noopener noreferrer"],["_blank","_blank"],true,true]""", r);
    }

    [Fact]
    public void A_numbered_list_keeps_its_first_number_and_a_table_is_drawn_as_a_table_with_text_cells()
    {
        var r = Run("""
            const root = render('1. a\n2. b\n\n## Next\n\n7. seven\n8. eight\n\n| Name | Note |\n| --- | --- |\n| `x` | **b** <b>h</b> [ok](https://e.com) [bad](javascript:alert(1)) |\n| only |');
            const ols = tags(root, 'ol');
            const table = tags(root, 'table')[0];
            console.log(JSON.stringify([ols.map(o => o.attrs.start ?? null), shape(table), tags(table, 'th').map(c => c.textContent),
              tags(table, 'td').length, tags(table, 'code')[0].textContent, tags(table, 'strong').length, tags(table, 'b').length,
              tags(table, 'a').map(a => a.attrs.href), table.textContent.includes('<b>h</b>'), table.textContent.includes('[bad](javascript:alert(1))'),
              all(root).some(e => e.className === 'md-table-wrap' && e.children[0] === table)]));
            """);
        if (r is null) return;
        Assert.Equal("""[[null,"7"],["thead","tbody"],["Name","Note"],3,"x",1,0,["https://e.com/"],true,true,true]""", r);
    }

    [Fact]
    public void A_table_cell_keeps_an_image_reference_as_written_and_a_divider_may_end_in_spaces()
    {
        var r = Run("""
            const ref = `![shot](attachment:${N1})`;
            const root = render(`| A | B |\n| --- | --- |   \n| ${ref} | x |\n\nAfter`);
            const table = tags(root, 'table')[0];
            const tdText = tags(table, 'td').map(c => c.textContent);
            const viewerTiles = tags(root, 'a').filter(a => a.className.includes('desc-tile')).length;
            const long = render('| A |\n|' + ' '.repeat(20000) + 'x\n');
            console.log(JSON.stringify([!!table, tdText[0] === ref, viewerTiles, tags(root, 'img').length, tags(long, 'table').length]));
            """);
        if (r is null) return;
        Assert.Equal("[true,true,0,0,0]", r);
    }

    [Fact]
    public void A_very_long_line_is_drawn_quickly_and_a_heading_loses_only_its_closing_marks()
    {
        var r = Run("""
            const gap = ' '.repeat(50000);
            const slow = ['a|\n' + gap + 'x|', 'a|\n|-' + gap + 'x|', 'a|\n|' + gap + 'x', '# a' + gap + 'b', '# ' + '#'.repeat(50000) + 'x', '# ' + '# '.repeat(25000) + 'x', gap + '- x', '-' + gap + 'x']
              .map(text => { const from = performance.now(); render(text); return Math.round(performance.now() - from); });
            const heads = ['# One ##', '## Two', '# a # b #', '# ##'].map(t => tags(render(t), /^##/.test(t) ? 'h2' : 'h1')[0].textContent);
            console.log(JSON.stringify([slow.filter(ms => ms > 500), heads]));
            """);
        if (r is null) return;
        Assert.Equal("""[[],["One","Two","a # b",""]]""", r);
    }

    [Fact]
    public void Brackets_wide_tables_and_deep_quotes_are_drawn_quickly_and_lose_no_text()
    {
        var r = Run("""
            const table = (columns, rows, row) => '|a'.repeat(columns) + '|\n' + '|-'.repeat(columns) + '|\n' + (row + '\n').repeat(rows);
            const slow = ['['.repeat(50000), '[a](x'.repeat(10000), '!['.repeat(25000), '- ' + ' '.repeat(50000) + 'x\u2028y', table(3000, 3000, '|'), table(60, 20000, '|'), '>'.repeat(50000) + ' x', '- a\n'.repeat(50000)]
              .map(text => { const from = performance.now(); render(text); return Math.round(performance.now() - from); });
            const wide = render(table(65, 1, '|last|'));
            const long = render(table(2, 6000, '|b|c|'));
            const quotes = render('>'.repeat(30) + ' deep');
            const lines = render('- one\u2028- two');
            console.log(JSON.stringify([slow.filter(ms => ms > 1000), tags(wide, 'table').length, wide.textContent.includes('|last|'),
              tags(long, 'td').length, long.textContent.split('b').length - 1, tags(quotes, 'blockquote').length, quotes.textContent.includes('deep'),
              tags(lines, 'li').length, tags(render('[a](https://e.com/?q[x]=(1)'), 'a').length]));
            """);
        if (r is null) return;
        Assert.Equal("[[],0,true,10000,6000,20,true,2,1]", r);
    }

    [Fact]
    public void Neighbouring_images_form_one_grid_and_a_single_image_is_one_tile()
    {
        var r = Run("""
            const many = render(`Shots:\n![a](attachment:${N1})\n![b](attachment:${N2}) ![c](attachment:${N1})\n\n![d](attachment:${N2})\n\nThen text ![e](attachment:${N1}) more`);
            const grids = all(many).filter(e => e.className === 'desc-grid');
            const one = render(`![only](attachment:${N1})`);
            const tile = tags(one, 'a')[0];
            console.log(JSON.stringify([shape(many), grids.map(g => g.children.length), shape(one), tags(one, 'a').length,
              tile.className.includes('desc-tile'), tags(tile, 'span')[0].textContent, tile.attrs.href.endsWith(N1)]));
            """);
        if (r is null) return;
        Assert.Equal("""[["p","div","p","div","p"],[4,1],["div"],1,true,"only",true]""", r);
    }

    [Fact]
    public void The_viewer_steps_through_the_pictures_of_every_part_of_a_description()
    {
        var parts = new Uri(WwwrootFiles.FullPath("js/descsections.js")).AbsoluteUri;
        var r = Run($"const {{ descriptionParts }} = await import('{parts}');\n" + """
            const { open } = descriptionParts(`![a](attachment:${N1})\n\n## Before\n\n![b](attachment:${N2})\n\n## After\n\n![c](attachment:${N1})`,
              { render: text => m.descriptionNodes(text, 'demo') });
            const tiles = open.flatMap(n => tags(n, 'a')).filter(a => a.className.includes('desc-tile'));
            const viewer = () => document.body.children.find(c => c.className === 'iv');
            const title = () => tags(viewer(), 'span').find(s => s.className === 'iv-title').textContent.replace(/[^\x20-\x7e]/g, '|');
            tiles[1].click();
            const seen = [title()];
            key('ArrowRight'); seen.push(title());
            key('ArrowRight'); seen.push(title());
            key('Escape');
            console.log(JSON.stringify([tiles.length, ...seen]));
            """);
        if (r is null) return;
        Assert.Equal("""[3,"b | 2 of 3","c | 3 of 3","a | 1 of 3"]""", r);
    }

    [Fact]
    public void The_viewer_opens_moves_closes_and_returns_the_focus()
    {
        var r = Run("""
            const root = render(`![a](attachment:${N1}) ![b](attachment:${N2}) ![c](attachment:${N1})`);
            const tiles = tags(root, 'a');
            tiles[1].focus();
            const click = tiles[1].click();
            const viewer = () => document.body.children.find(c => c.className === 'iv');
            const title = () => tags(viewer(), 'span').find(s => s.className === 'iv-title').textContent.replace(/[^\x20-\x7e]/g, '|');
            const opened = [!!viewer(), click.prevented, title()];
            key('ArrowRight'); const afterNext = title();
            key('ArrowRight'); const wrapped = title();
            key('ArrowLeft'); const afterPrev = title();
            const next = tags(viewer(), 'button').find(b => b.className.includes('iv-next')); next.click();
            const byButton = title();
            const original = tags(viewer(), 'a')[0];
            const keep = [original.attrs.target, original.attrs.href.endsWith(N1) || original.attrs.href.endsWith(N2)];
            key('Escape');
            const closed = !viewer(); const back = document.activeElement === tiles[1];
            tiles[0].click({ ctrlKey: true }); const modified = !viewer();
            tiles[0].click(); const overlay = viewer(); overlay.fire('click', { target: overlay });
            console.log(JSON.stringify([opened, afterNext, wrapped, afterPrev, byButton, keep, closed, back, modified, !viewer()]));
            """);
        if (r is null) return;
        Assert.Equal("""[[true,true,"b | 2 of 3"],"c | 3 of 3","a | 1 of 3","c | 3 of 3","a | 1 of 3",["_blank",true],true,true,true,true]""", r);
    }

    [Fact]
    public void A_link_to_a_task_mockup_shows_the_mockup_in_a_sandboxed_frame_and_other_relative_links_stay_text()
    {
        var r = Run("""
            const root = render('### Mockup\n\n[docs/design/task-743-mockup.html](docs/design/task-743-mockup.html)\n\nText [other](docs/design/x.html) [up](../docs/design/task-1-mockup.html)');
            const frame = tags(root, 'iframe')[0];
            const figure = all(root).find(e => e.className === 'desc-mockup');
            const link = tags(figure, 'a')[0];
            console.log(JSON.stringify([shape(root), tags(root, 'iframe').length, frame.attrs.src, frame.attrs.sandbox,
              link.attrs.href, link.attrs.target, root.textContent.includes('[other](docs/design/x.html)'),
              root.textContent.includes('[up](../docs/design/task-1-mockup.html)')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["h3","figure","p"],1,"/api/projects/demo/tasks/743/mockup","","/api/projects/demo/tasks/743/mockup","_blank",true,true]""", r);
    }

    [Fact]
    public void A_relative_link_to_a_repository_file_shows_a_preview_with_Enlarge_and_Open_the_file_and_a_missing_file_says_so()
    {
        var r = Run("""
            const settle = () => new Promise(r => setTimeout(r, 0));
            const html = 'docs/mockups/card/Company.html', png = 'docs/mockups/card/shot.png';
            const text = `[${html}](${html})\n\n[${png}](${png})\n\nno: [a](/abs/x.html) [b](../x.html) [c](docs/.git/x.html) [d](docs/x.txt) [e](https://example.com/x.html)`;
            const root = m.descriptionNodes(text, 'demo', 7, { check: async url => !url.includes('shot') })[0];
            await settle();
            const figures = all(root).filter(e => e.tagName === 'figure');
            const [first, second] = figures;
            const frame = tags(first, 'iframe')[0];
            const buttons = tags(first, 'button').map(b => b.textContent);
            const open = tags(first, 'a')[0];
            const enlarge = tags(first, 'button')[0];
            enlarge.click();
            const win = () => all(document.body).find(e => e.className === 'rf-overlay');
            const opened = !!win();
            const windowFrame = tags(win(), 'iframe')[0];
            const windowLink = tags(win(), 'a')[0];
            key('Escape');
            const byKey = !win() && document.activeElement === enlarge;
            enlarge.click();
            const overlay = win();
            overlay.fire('click', { target: all(overlay).find(e => e.className === 'rf-window') });
            const inside = !!win();
            overlay.fire('click', { target: overlay });
            const byClick = !win() && document.activeElement === enlarge;
            console.log(JSON.stringify([figures.length, frame.attrs.src, frame.attrs.sandbox, buttons, open.textContent, open.attrs.href === frame.attrs.src,
              opened, windowFrame.attrs.sandbox, windowLink.attrs.target, byKey, inside, byClick,
              tags(second, 'iframe').length + tags(second, 'img').length, second.textContent,
              root.textContent.includes('[d](docs/x.txt)'), root.textContent.includes('[b](../x.html)')]));
            """);
        if (r is null) return;
        Assert.Equal("""[2,"/api/projects/demo/tasks/7/repo-file?path=docs%2Fmockups%2Fcard%2FCompany.html","",["Enlarge"],"Open the file ↗",true,true,"","_blank",true,true,true,0,"This file is not in the repository.docs/mockups/card/shot.png",true,true]""", r);
    }
}
