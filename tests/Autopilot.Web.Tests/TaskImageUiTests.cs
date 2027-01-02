using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real js/attachments.js and the markdown renderer in Node on a tiny fake DOM: how a description shows its
/// images and how a text area takes new ones. The tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskImageUiTests
{
    private const string Setup = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.value = ''; this.readOnly = false; this.scrollHeight = 0; this.innerHTML = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          dispatchEvent(ev) { this.fire(ev.type, ev); }
          append(...c) { this.children.push(...c); }
          replaceChildren() { this.children = []; }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { this.fire('click'); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const tags = (el, t) => all(el).filter(e => e.tagName === t);
        const NAME = '0123456789abcdef0123456789abcdef.png';
        const png = name => ({ name, type: 'image/png', size: 10 });
        function area(value = '') {
          const a = new El('textarea'); a.value = value; a.selectionStart = a.selectionEnd = value.length; return a;
        }
        const event = extra => { const ev = { prevented: false, preventDefault() { this.prevented = true; }, ...extra }; return ev; };
        """;

    private static string? Run(string body)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/attachments.js")).AbsoluteUri;
        var editor = new Uri(WwwrootFiles.FullPath("js/taskedit-editor.js")).AbsoluteUri;
        var script = Setup + $"\nconst m = await import('{module}'); const md = await import('{editor}');\n{body}";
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
    public void The_preview_shows_stored_images_and_never_loads_remote_or_other_ones()
    {
        var r = Run("""
            const out = [
              md.renderMarkdown(`![a_b_c](attachment:${NAME})`, { project: 'my app' }),
              md.renderMarkdown(`![x](attachment:${NAME})`),
              md.renderMarkdown('![pic](https://example.com/p.png)', { project: 'demo' }),
              md.renderMarkdown('![](http://example.com/p.png)', { project: 'demo' }),
              md.renderMarkdown('![x](attachment:../../autopilot.db) ![y](data:image/png;base64,AA) ![z](javascript:alert(1))', { project: 'demo' }),
              md.renderMarkdown(`!["><script>](attachment:${NAME})`, { project: 'demo' })];
            console.log(JSON.stringify([out[0], out[1].includes('<img'), out[2], out[3].includes('<img'), out[4].includes('<img') || out[4].includes('href'), out[5].includes('<script')]));
            """);
        if (r is null) return;
        var parts = JsonDocument.Parse(r).RootElement;
        Assert.Equal("<p><img src=\"/api/projects/my%20app/attachments/0123456789abcdef0123456789abcdef.png\" alt=\"a_b_c\" loading=\"lazy\"></p>", parts[0].GetString());
        Assert.False(parts[1].GetBoolean());
        Assert.Equal("<p><a href=\"https://example.com/p.png\" rel=\"noopener noreferrer\" target=\"_blank\">pic</a></p>", parts[2].GetString());
        Assert.False(parts[3].GetBoolean());
        Assert.False(parts[4].GetBoolean());
        Assert.False(parts[5].GetBoolean());
    }

    [Fact]
    public void A_description_shows_stored_images_as_tiles_and_never_loads_remote_ones()
    {
        var r = Run("""
            const root = m.descriptionNodes(`Before <b>\n![shot](attachment:${NAME})\nafter ![r](https://example.com/p.png)`, 'demo')[0];
            const tile = tags(root, 'a').find(a => a.className.includes('desc-tile'));
            const remote = tags(root, 'a').find(a => a.attrs.href === 'https://example.com/p.png');
            console.log(JSON.stringify([root.children.map(c => c.tagName), tile.attrs.href.endsWith(NAME), tile.children[0].tagName,
              tile.children[0].attrs.src === tile.attrs.href, tile.children[0].attrs.alt, !!remote, tags(root, 'img').length,
              root.children[0].textContent, m.descriptionNodes('no image', 'demo')[0].children[0].textContent]));
            """);
        if (r is null) return;
        Assert.Equal("""[["p","div","p"],true,"img",true,"shot",true,1,"Before <b>\n","no image"]""", r);
    }

    [Fact]
    public void A_tracker_attachment_is_shown_through_the_server_and_other_remote_images_stay_links()
    {
        var r = Run("""
            const att = 'https://dev.azure.com/o/p/_apis/wit/attachments/1?fileName=a.png';
            const root = m.descriptionNodes(`![shot](${att}) ![r](https://example.com/p.png) ![h](http://dev.azure.com/o/_apis/wit/attachments/2)`, 'my app')[0];
            console.log(JSON.stringify([tags(root, 'img').map(i => i.attrs.src), m.trackerImageUrl('demo', 'https://example.com/_apis/wit/workitems/1'), m.trackerImageUrl('demo', 'nope')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["/api/projects/my%20app/tracker-image?url=https%3A%2F%2Fdev.azure.com%2Fo%2Fp%2F_apis%2Fwit%2Fattachments%2F1%3FfileName%3Da.png"],null,null]""", r);
    }

    [Fact]
    public void Picked_images_are_uploaded_in_order_written_at_the_caret_and_previewed()
    {
        var r = Run("""
            const a = area('Look:');
            let inputs = 0;
            a.addEventListener('input', () => inputs++);
            const sent = [];
            const names = [NAME, 'f'.repeat(32) + '.png'];
            const row = m.imageInput(a, { key: 'demo', send: async f => { sent.push(f.name); return { name: names[sent.length - 1] }; }, report: () => {} });
            const picker = tags(row, 'input')[0];
            picker.files = [png('first [1].png'), png('second.png')];
            picker.fire('change');
            await row.settled();
            console.log(JSON.stringify([sent, a.value === `Look:\n![first 1](attachment:${names[0]})\n![second](attachment:${names[1]})\n`, inputs, tags(row, 'img').length, picker.attrs.accept]));
            """);
        if (r is null) return;
        Assert.Equal("""[["first [1].png","second.png"],true,2,2,"image/png,image/jpeg,image/gif,image/webp"]""", r);
    }

    [Fact]
    public void Paste_and_drop_add_images_and_leave_pasted_text_alone()
    {
        var r = Run("""
            const a = area();
            const sent = [];
            const row = m.imageInput(a, { key: 'demo', send: async f => { sent.push(f.name); return { name: NAME }; }, report: () => {} });
            const withText = event({ clipboardData: { files: [png('cells.png')], getData: () => 'A1\tB1' } });
            a.fire('paste', withText);
            const shot = event({ clipboardData: { files: [png('shot.png')], getData: () => '' } });
            a.fire('paste', shot);
            const over = event({ dataTransfer: { types: ['Files'], files: [] } });
            a.fire('dragover', over);
            const drop = event({ dataTransfer: { types: ['Files'], files: [png('dropped.png')] } });
            a.fire('drop', drop);
            const textDrop = event({ dataTransfer: { types: ['text/plain'], files: [] } });
            a.fire('drop', textDrop);
            await row.settled();
            console.log(JSON.stringify([sent, withText.prevented, shot.prevented, over.prevented, drop.prevented, textDrop.prevented]));
            """);
        if (r is null) return;
        Assert.Equal("""[["shot.png","dropped.png"],false,true,true,true,false]""", r);
    }

    [Fact]
    public void A_wrong_type_a_large_file_and_a_refused_upload_are_reported_and_change_nothing()
    {
        var r = Run("""
            const a = area('text');
            const said = [];
            const sent = [];
            const row = m.imageInput(a, { key: 'demo', send: async f => { sent.push(f.name); throw new Error('The server said no.'); }, report: t => said.push(t) });
            await row.add([{ name: 'v.svg', type: 'image/svg+xml', size: 10 }, { name: 'big.png', type: 'image/png', size: m.MAX_IMAGE_BYTES + 1 }, png('ok.png')]);
            console.log(JSON.stringify([sent, said.length, said[2], a.value]));
            """);
        if (r is null) return;
        Assert.Equal("""[["ok.png"],3,"The server said no.","text"]""", r);
    }

    [Fact]
    public void The_task_editor_takes_images_only_when_it_has_a_project_and_is_not_read_only()
    {
        var r = Run($$"""
            const st = await import('{{new Uri(WwwrootFiles.FullPath("js/taskedit-store.js")).AbsoluteUri}}');
            const store = () => st.createChangeStore({ text: { value: `![s](attachment:${NAME})` } });
            const editable = md.TextEditor({ store: store(), project: 'demo' });
            const locked = md.TextEditor({ store: store(), project: 'demo', readOnly: true });
            const bare = md.TextEditor({ store: store() });
            locked.show('preview');
            editable.show('preview');
            console.log(JSON.stringify([!!editable.images, !!locked.images, !!bare.images, locked.preview.innerHTML.includes('<img'), editable.images.hidden]));
            """);
        if (r is null) return;
        Assert.Equal("[true,false,false,true,true]", r);
    }

    [Fact]
    public void Every_place_that_shows_or_edits_a_description_uses_the_shared_module()
    {
        var tasks = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        // The second argument after the project key is the task id the linked repository files are read for.
        Assert.Contains("descriptionNodes(description, key, group.id)", tasks, StringComparison.Ordinal);
        Assert.Contains("descriptionNodes(story, key, t.number)", tasks, StringComparison.Ordinal);
        // The three description forms: new task, new task in a group, edit.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(tasks, @"imageInput\(body, "));
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(tasks, @"await images\??\.settled\(\)"));
    }
}
