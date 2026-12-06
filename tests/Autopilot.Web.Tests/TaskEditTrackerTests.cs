using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Read-only mode of the task edit page for tracker projects (step 12): run in Node on a tiny fake DOM, CSS read as text.</summary>
public sealed class TaskEditTrackerTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.style = {}; this.disabled = false; this.readOnly = false; this.value = ''; this.hidden = false; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren(...c) { this.children = [...c]; }
          async click() { if (this.disabled) return; for (const f of this.listeners.click || []) await f({}); }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          find(part) { if (this.attrs['data-part'] === part) return this; for (const c of this.children) { const r = c.find?.(part); if (r) return r; } return null; }
          findAll(cls, out = []) { if ((this.className || '').split(' ').includes(cls)) out.push(this); for (const c of this.children) c.findAll?.(cls, out); return out; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        """;

    private const string Mk = "const mk = () => S.createChangeStore({ title: { label: 'Title', value: 'Sample task' }, text: { label: 'Text', value: 'Some text' }, labels: { label: 'Labels', value: ['ui'] }, paths: { label: 'Paths', value: [] } });\n"
        + "const opts = (o = {}) => ({ readOnly: true, trackerUrl: 'https://tracker.example/7', lastSyncedAt: new Date(2026, 10, 30, 14, 5), openTracker: u => opened.push(u), onTriage: async () => { tri++; }, onAddToPool: async () => { pool++; }, ...o });\n"
        + "const opened = []; let tri = 0, pool = 0; let closed = 0;\n";

    private static JsonElement? Run(string body)
    {
        string Uri(string f) => new Uri(WwwrootFiles.FullPath("js/" + f)).AbsoluteUri;
        var script = FakeDom + $"\nconst S = await import('{Uri("taskedit-store.js")}'); const T = await import('{Uri("taskedit.js")}'); const L = await import('{Uri("taskedit-lock.js")}');\n{body}";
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

    private static string Css() => File.ReadAllText(WwwrootFiles.FullPath("app.css")).Replace("\r\n", "\n");

    [Fact]
    public void TrackerProps_marks_a_task_with_an_external_id_or_url_as_read_only()
    {
        var r = Run("console.log(JSON.stringify([L.trackerProps({ task: { externalId: 'T-1', externalUrl: 'https://t/1' }, lastSyncedAt: '2026-11-30T10:00:00Z' }),"
            + " L.trackerProps({ task: { externalUrl: 'https://t/2' } }), L.trackerProps({ task: { externalId: 'T-3' } }), L.trackerProps({ task: {} }), L.trackerProps(null)]));");
        if (r is null) return;
        Assert.Equal("[{\"readOnly\":true,\"trackerUrl\":\"https://t/1\",\"lastSyncedAt\":\"2026-11-30T10:00:00Z\"},{\"readOnly\":true,\"trackerUrl\":\"https://t/2\",\"lastSyncedAt\":null},"
            + "{\"readOnly\":true,\"trackerUrl\":null,\"lastSyncedAt\":null},{\"readOnly\":false,\"trackerUrl\":null,\"lastSyncedAt\":null},{\"readOnly\":false,\"trackerUrl\":null,\"lastSyncedAt\":null}]", r.Value.GetRawText());
    }

    [Fact]
    public async Task TrackerProps_reads_the_real_JSON_of_the_task_detail_endpoint()
    {
        await using var ui = new UiFixture();
        var (created, _) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.Equal(HttpStatusCode.Created, created);
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        tasks.Import(new TaskImport("7", "From the tracker", "Body", [], false, "https://tracker.example/7"));
        tasks.Add("Local task");
        var (s1, tracker) = await ui.GetAsync("/api/projects/shop/tasks/1");
        var (s2, local) = await ui.GetAsync("/api/projects/shop/tasks/2");
        Assert.Equal(HttpStatusCode.OK, s1);
        Assert.Equal(HttpStatusCode.OK, s2);

        var r = Run($"console.log(JSON.stringify([L.trackerProps({tracker.GetRawText()}), L.trackerProps({local.GetRawText()})]));");
        if (r is null) return;
        var first = r.Value[0];
        Assert.True(first.GetProperty("readOnly").GetBoolean());
        Assert.Equal("https://tracker.example/7", first.GetProperty("trackerUrl").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("lastSyncedAt").ValueKind);
        Assert.False(r.Value[1].GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public async Task TrackerProps_carries_the_sync_time_of_the_real_detail_JSON()
    {
        await using var ui = new UiFixture();
        var (created, _) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.Equal(HttpStatusCode.Created, created);
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        var importer = new TrackerImportService(tasks);
        await importer.ImportAsync(new OneItemSource(new WorkItem("7", "From the tracker", "Body", [], "https://tracker.example/7", "Active")), null, dryRun: false, default);
        var stored = Assert.NotNull(tasks.LastSyncedAt());
        var (status, detail) = await ui.GetAsync("/api/projects/shop/tasks/1");
        Assert.Equal(HttpStatusCode.OK, status);

        var r = Run($"console.log(JSON.stringify(L.trackerProps({detail.GetRawText()})));");
        if (r is null) return;
        Assert.True(r.Value.GetProperty("readOnly").GetBoolean());
        Assert.Equal(stored, r.Value.GetProperty("lastSyncedAt").GetDateTimeOffset());
    }

    private sealed class OneItemSource(WorkItem item) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public void The_edit_page_loads_the_detail_and_gives_the_tracker_props_to_renderShell()
    {
        var r = Run(Mk + "const urls = []; const get = async u => { urls.push(u); return { task: { externalId: 'T-7', externalUrl: 'https://tracker.example/7' }, lastSyncedAt: '2026-11-30T14:05:00' }; };"
            + " const o = await T.shellOptions('my proj', 7, get, { store: mk(), imageProject: 'my proj' }); const e = T.renderShell(7, o);"
            + " const bad = await T.shellOptions('p', 8, async () => { throw new Error('x'); }, { imageProject: 'p' });"
            + " console.log(JSON.stringify([urls, o.readOnly, o.trackerUrl, o.imageProject, e.find('te-tracker-banner-text').textContent, e.find('te-open-tracker').getAttribute('href'), e.find('te-save').hidden, bad.readOnly, bad.imageProject]));");
        if (r is null) return;
        Assert.Equal("[[\"/projects/my%20proj/tasks/7\"],true,\"https://tracker.example/7\",\"my proj\",\"Title, text and labels are edited in the tracker. Last sync: 2026-11-30 14:05.\",\"https://tracker.example/7\",true,false,\"p\"]", r.Value.GetRawText());
    }

    [Fact]
    public void The_tasks_page_builds_the_edit_shell_from_shellOptions()
    {
        var js = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        Assert.Contains("await shellOptions(ctx.key, sel.id, get,", js);
        Assert.Contains("renderShell(sel.id, opts)", js);
    }

    [Fact]
    public void Banner_names_the_sync_time_or_says_Not_synced_yet()
    {
        var r = Run(Mk + "const a = T.renderShell(7, { store: mk(), ...opts() }); const b = T.renderShell(7, { store: mk(), ...opts({ lastSyncedAt: null }) });"
            + " console.log(JSON.stringify([a.find('te-tracker-banner-text').textContent, b.find('te-tracker-banner-text').textContent, a.find('te-tracker-banner').getAttribute('role')]));");
        if (r is null) return;
        Assert.Equal("[\"Title, text and labels are edited in the tracker. Last sync: 2026-11-30 14:05.\",\"Title, text and labels are edited in the tracker. Not synced yet.\",\"status\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Local_task_has_no_banner_and_keeps_Save_Discard_Close_and_editable_fields()
    {
        var r = Run(Mk + "const s = mk(); const e = T.renderShell(7, { store: s, onTriage: async () => {}, actions: { close: async () => {} } });"
            + " const t = e.find('te-title'); t.value = 'Changed'; t.fire('input');"
            + " console.log(JSON.stringify([e.find('te-tracker-banner'), e.find('te-save').hidden, e.find('te-discard').hidden, e.find('te-close').textContent, e.find('te-open-tracker').hidden,"
            + " t.readOnly, e.editor.textarea.readOnly, s.isDirty(), e.find('te-title-lock'), e.find('te-text-lock'), e.panel.labelChips.findAll('te-chip-x').length, e.panel.labelChips.findAll('te-label-input').length]));");
        if (r is null) return;
        Assert.Equal("[null,false,false,\"Close\",true,false,false,true,null,null,1,1]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_fields_are_read_only_locked_and_cannot_change_the_store()
    {
        var r = Run(Mk + "const s = mk(); const e = T.renderShell(7, { store: s, ...opts() });"
            + " const t = e.find('te-title'); t.value = 'Changed'; t.fire('input'); const a = e.editor.textarea; a.value = 'Other'; a.fire('input');"
            + " console.log(JSON.stringify([t.readOnly, a.readOnly, s.isDirty(), s.get('title'), s.get('text'), t.className.includes('is-locked'), a.className.includes('is-locked'),"
            + " !!e.find('te-title-lock'), !!e.find('te-text-lock'), e.panel.labelChips.findAll('te-chip').length, e.panel.labelChips.findAll('te-chip-x').length, e.panel.labelChips.findAll('te-label-input').length]));");
        if (r is null) return;
        Assert.Equal("[true,true,false,\"Sample task\",\"Some text\",true,true,true,true,1,0,0]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_header_has_no_Save_or_Discard_and_the_primary_action_is_a_safe_link()
    {
        var r = Run(Mk + "const e = T.renderShell(7, { store: mk(), ...opts() }); const link = e.find('te-open-tracker');"
            + " console.log(JSON.stringify([e.find('te-save').hidden, e.find('te-discard').hidden, link.tagName, link.textContent, link.getAttribute('href'), link.getAttribute('target'), link.getAttribute('rel'), link.hidden, link.className.split(' ').includes('p')]));");
        if (r is null) return;
        Assert.Equal("[true,true,\"a\",\"Open in tracker\",\"https://tracker.example/7\",\"_blank\",\"noopener noreferrer\",false,true]", r.Value.GetRawText());
    }

    [Fact]
    public void Close_in_tracker_opens_the_link_without_asking_or_calling_close()
    {
        var r = Run(Mk + "let asked = 0; const e = T.renderShell(7, { store: mk(), confirm: async () => { asked++; return true; }, actions: { close: async () => { closed++; }, reopen: async () => { closed++; } }, ...opts() });"
            + " const c = e.find('te-close'); const label = c.textContent; await c.click();"
            + " console.log(JSON.stringify([label, c.disabled, opened, asked, closed, e.header.mode.state]));");
        if (r is null) return;
        Assert.Equal("[\"Close in tracker\",false,[\"https://tracker.example/7\"],0,0,\"open\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Triage_and_Add_to_pool_still_act_at_once_in_tracker_mode()
    {
        var r = Run(Mk + "const e = T.renderShell(7, { store: mk(), ...opts() }); await e.find('te-triage').click(); await e.find('te-add-pool').click();"
            + " console.log(JSON.stringify([tri, pool, e.find('te-triage').disabled, e.find('te-add-pool').disabled, e.panel.inert === true]));");
        if (r is null) return;
        Assert.Equal("[1,1,false,false,false]", r.Value.GetRawText());
    }

    [Fact]
    public void Paths_change_in_tracker_mode_is_saved_as_a_path_only_body()
    {
        var r = Run(Mk + "const bodies = []; const s = mk(); const e = T.renderShell(7, { store: s, version: 3, actions: { save: async (n, b) => { bodies.push(b); return { version: 4 }; } }, ...opts() });"
            + " s.set('paths', ['src/**']); await e.header.requestSave();"
            + " console.log(JSON.stringify(bodies));");
        if (r is null) return;
        var body = r.Value[0];
        Assert.False(body.TryGetProperty("title", out _));
        Assert.False(body.TryGetProperty("text", out _));
        Assert.False(body.TryGetProperty("labels", out _));
        Assert.Equal("src/**", body.GetProperty("paths")[0].GetString());
    }

    [Fact]
    public void Phone_tracker_bar_has_no_Save_or_Discard_and_Close_reads_Close_in_tracker()
    {
        var r = Run(Mk + "const e = T.renderShell(7, { phone: true, store: mk(), ...opts() }); const bar = e.find('te-bottombar');"
            + " const parts = bar.children.map(c => c.attrs['data-part']); await e.find('te-more').click();"
            + " console.log(JSON.stringify([parts, e.find('te-sheet-close').textContent, !!e.find('te-tracker-banner')]));");
        if (r is null) return;
        Assert.Equal("[[\"te-bar-triage\",\"te-open-tracker\",\"te-more\"],\"Close in tracker\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_css_uses_warm_tokens_a_dashed_border_and_44px_touch_targets()
    {
        var css = Css();
        Assert.Contains(".te-title.is-locked, .te-textarea.is-locked { background: transparent; border: 1px dashed var(--muted); }", css);
        var start = css.IndexOf("/* Task edit, tracker projects", StringComparison.Ordinal);
        var end = css.IndexOf("/* Task edit, phone layout", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var block = css[start..end];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", block);
        Assert.Contains(".te-info {", block);
        Assert.Contains("min-height: var(--h-touch)", block);
    }
}
