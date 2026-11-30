using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The task edit page for tracker projects (js/taskedit.js, js/taskedit-header.js): info banner, read only title,
/// text and labels, no Save or Discard, 'Open in tracker' and 'Close in tracker'. Runs in Node on a tiny fake DOM.
/// Does nothing without Node.
/// </summary>
public sealed class TaskEditTrackerTests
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
          findClass(cls, out = []) { if (this.className.split(' ').includes(cls)) out.push(this); for (const c of this.children) c.findClass?.(cls, out); return out; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const mkStore = () => S.createChangeStore({
          title: { label: 'Title', value: 'Sample task' }, text: { label: 'Text', value: 'Sample text' }, labels: { label: 'Labels', value: ['ui'] },
          paths: { label: 'Paths', value: ['src/Sample/**'] }, parent: { label: 'Parent', value: 4 } });
        const URL_ = 'https://tracker.example/items/42';
        """;

    private static JsonElement? Run(string body)
    {
        string Uri(string f) => new Uri(WwwrootFiles.FullPath("js/" + f)).AbsoluteUri;
        var script = FakeDom.Replace("const mkStore", $"const S = await import('{Uri("taskedit-store.js")}'); const T = await import('{Uri("taskedit.js")}');\nconst mkStore") + "\n" + body;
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
    public void Banner_says_what_is_edited_in_the_tracker_with_the_sync_time_or_Not_synced_yet()
    {
        var r = Run("const a = T.renderShell(42, { store: mkStore(), readOnly: true, externalUrl: URL_, lastSyncedAt: '2026-11-30T12:30:00Z' }).find('te-tracker-banner').textContent;"
            + "const b = T.renderShell(42, { store: mkStore(), readOnly: true, externalUrl: URL_, lastSyncedAt: null }).find('te-tracker-banner').textContent;"
            + "console.log(JSON.stringify([a.startsWith('Title, text and labels are edited in the tracker.'), /Last synced \\d{4}-\\d\\d-\\d\\d \\d\\d:\\d\\d/.test(a), a.includes('Not synced yet'),"
            + "b.startsWith('Title, text and labels are edited in the tracker.'), b.includes('Not synced yet'), b.includes('Last synced')]));");
        if (r is null) return;
        Assert.Equal("[true,true,false,true,true,false]", r.Value.GetRawText());
    }

    [Fact]
    public void A_local_task_has_no_banner_and_keeps_Save_Discard_Close_and_editable_fields()
    {
        var r = Run("const p = T.renderShell(5, { store: mkStore(), actions: { save: async () => ({}) } }); const e = p.header;"
            + "console.log(JSON.stringify([p.find('te-tracker-banner'), e.find('te-save') !== null, e.find('te-discard') !== null, e.find('te-close').textContent,"
            + "e.find('te-open-tracker'), e.find('te-title-lock'), e.find('te-title').readOnly, p.editor.textarea.readOnly, p.find('te-text-lock')]));");
        if (r is null) return;
        Assert.Equal("[null,true,true,\"Close\",null,null,false,false,null]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_title_and_text_are_read_only_locked_and_leave_the_store_alone()
    {
        var r = Run("const store = mkStore(); const p = T.renderShell(42, { store, readOnly: true, externalUrl: URL_ });"
            + "const t = p.header.find('te-title'); t.value = 'Changed'; t.fire('input'); const a = p.editor.textarea; a.value = 'Changed text'; a.fire('input');"
            + "console.log(JSON.stringify([t.readOnly, a.readOnly, a.className.includes('te-locked'), p.header.find('te-title-lock') !== null, p.find('te-text-lock') !== null,"
            + "store.get('title'), store.get('text'), store.isDirty()]));");
        if (r is null) return;
        Assert.Equal("[true,true,true,true,true,\"Sample task\",\"Sample text\",false]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_labels_are_chips_without_remove_button_or_add_input_while_paths_stay_editable()
    {
        var r = Run("const p = T.renderShell(42, { store: mkStore(), readOnly: true, externalUrl: URL_ });"
            + "const chips = p.panel.labelChips; const text = chips.textContent; const hasInput = (el) => el.tagName === 'input' || (el.children || []).some(hasInput);"
            + "console.log(JSON.stringify([text.includes('ui'), chips.findClass('te-chip-x').length, hasInput(chips), p.panel.sections.Paths.disabled === true,"
            + "p.header.find('te-triage').hidden, p.header.find('te-add-pool').hidden]));");
        if (r is null) return;
        Assert.Equal("[true,0,false,false,true,true]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_header_has_no_Save_or_Discard_and_the_primary_action_is_a_safe_new_tab_link()
    {
        var r = Run("const e = T.renderShell(42, { store: mkStore(), readOnly: true, externalUrl: URL_ }).header; const a = e.find('te-open-tracker');"
            + "console.log(JSON.stringify([e.find('te-save'), e.find('te-discard'), a.tagName, a.textContent, a.attrs.href, a.attrs.target, a.attrs.rel, a.className.includes('primary')]));");
        if (r is null) return;
        Assert.Equal("[null,null,\"a\",\"Open in tracker\",\"https://tracker.example/items/42\",\"_blank\",\"noopener noreferrer\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Close_in_tracker_opens_the_link_without_closing_or_asking()
    {
        var r = Run("const opened = []; let closes = 0; let asked = 0;"
            + "const e = T.renderShell(42, { store: mkStore(), readOnly: true, externalUrl: URL_, openLink: u => opened.push(u), confirm: async () => { asked++; return true; }, actions: { close: async () => { closes++; } } }).header;"
            + "const c = e.find('te-close'); const label = c.textContent; await c.click(); console.log(JSON.stringify([label, c.disabled, opened, closes, asked]));");
        if (r is null) return;
        Assert.Equal("[\"Close in tracker\",false,[\"https://tracker.example/items/42\"],0,0]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_triage_and_add_to_pool_still_act_at_once()
    {
        var r = Run("const calls = []; const e = T.renderShell(42, { store: mkStore(), readOnly: true, externalUrl: URL_, onTriage: async () => { calls.push('triage'); }, onAddToPool: async () => { calls.push('pool'); } }).header;"
            + "await e.find('te-triage').click(); await e.find('te-add-pool').click(); console.log(JSON.stringify(calls));");
        if (r is null) return;
        Assert.Equal("[\"triage\",\"pool\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_paths_changes_save_with_the_page_as_a_path_only_body()
    {
        var r = Run("const bodies = []; const store = mkStore(); store.set('paths', ['src/Other/**']);"
            + "const p = T.renderShell(42, { store, readOnly: true, externalUrl: URL_, version: 2, actions: { save: async (n, body) => { bodies.push(body); return { version: 3 }; } } });"
            + "await p.header.requestSave(); console.log(JSON.stringify(bodies));");
        if (r is null) return;
        Assert.Equal("[{\"paths\":[\"src/Other/**\"],\"parent\":4,\"state\":\"open\",\"version\":2}]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_detection_and_sync_text()
    {
        var r = Run("console.log(JSON.stringify([T.isTrackerTask({ externalId: 'X-1' }), T.isTrackerTask({ externalUrl: 'https://t.example/1' }), T.isTrackerTask({}), T.isTrackerTask(null), T.syncText(null), T.syncText('nonsense')]));");
        if (r is null) return;
        Assert.Equal("[true,true,false,false,\"Not synced yet\",\"Not synced yet\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_css_uses_tokens_dashed_fields_and_44px_targets_on_a_phone()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-tracker-banner\s*\{[^}]*var\(--blue-soft\)", css);
        Assert.Matches(@"\.te-textarea\[readonly\]\.te-locked\s*\{[^}]*1px dashed var\(--faint\)", css);
        Assert.Matches(@"\.te-lock\s*\{[^}]*var\(--muted\)", css);
        Assert.Matches(@"max-width: 600px\)\s*\{\s*\.te-open-tracker\s*\{[^}]*var\(--h-touch\)", css);
        var js = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        Assert.Contains("trackerShellOptions", js);
    }
}
