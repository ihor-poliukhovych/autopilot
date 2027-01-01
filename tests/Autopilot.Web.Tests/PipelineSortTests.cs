using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The Pipeline page sort by activity, stable refresh, remembered sort and the running row text. Runs in Node (skipped when Node is missing).</summary>
public sealed class PipelineSortTests
{
    private const string FakeApi = "export const get = () => {}; export const post = () => {}; export const put = () => {};\n";

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.set = new Set(); this.kids = []; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.set = new Set(String(v).split(' ').filter(Boolean)); }
          get classList() { const s = this.set; return { toggle: (c, on) => (on ? s.add(c) : s.delete(c)), contains: c => s.has(c) }; }
          append(...k) { this.kids.push(...k); }
        }
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }) };
        const { sortItems, stableOrder, readSort, saveSort, runningLine, matches } = await import('./pipeline.js');
        const mem = () => { const m = new Map(); return { getItem: k => (m.has(k) ? m.get(k) : null), setItem: (k, v) => m.set(k, v), m }; };
        const throwing = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); } };

        const merged = (id, at) => ({ id, lastRun: { id: 'r' + id, humanDecision: 'merged', outcome: 'success', finishedAt: at } });
        const items = [
          merged(1, '2026-01-01T00:00:00Z'),
          { id: 2, inPool: true, triage: { label: 'agent-ready' } },
          { id: 3, lastRun: { id: 'r3', outcome: 'failed', finishedAt: '2026-03-01T00:00:00Z' } },
          { id: 4, triage: { label: 'agent-ready' } },
          merged(5, '2026-02-01T00:00:00Z'),
          { id: 6 },
          { id: 7 },
          { id: 8, triage: { label: 'needs-human' } },
        ];
        const cards = { 6: { actionDue: true, labels: [] } };
        const jobs = new Map([
          ['4', { id: 'j4', workItemId: 4, startedAt: '2026-04-01T10:00:00Z' }],
          ['7', { id: 'j7', workItemId: 7, startedAt: '2026-04-01T11:00:00Z' }],
        ]);
        const ids = l => l.map(i => i.id);
        const activity = ids(sortItems(items, 'activity', jobs, cards));
        const newest = ids(sortItems(items, 'newest', jobs, cards));
        const number = ids(sortItems(items, 'number', jobs, cards));
        const unchanged = ids(items);

        // stable refresh: previous order kept, removed dropped, new at the end
        const refreshed = stableOrder([4, 7, 6, 2], [7, 9, 2, 6, 10]);
        const first = stableOrder(null, [3, 1, 2]);

        // remembered sort
        const s = mem();
        const def = readSort('a', s);
        saveSort('a', 'newest', s);
        const restored = readSort('a', s), other = readSort('b', s);
        s.setItem('autopilot.pipeline.sort.c', 'garbage');
        const corrupt = readSort('c', s);
        const unavailable = readSort('a', throwing), noStorage = readSort('a', null);
        let saveOk = true; try { saveSort('a', 'number', throwing); } catch { saveOk = false; }

        // running row text
        const now = new Date('2026-04-01T10:05:00Z').getTime();
        const line = runningLine({ step: 'Build', startedAt: '2026-04-01T10:00:00Z' }, now);
        const lineStep = runningLine({ step: 'Gate', startedAt: '2026-04-01T10:00:00Z', stepStartedAt: '2026-04-01T10:04:00Z' }, now);

        // running filter combines with the others
        const f = { running: true, active: new Set(['4', '7']), state: 'open', assignee: '', release: '', label: '' };
        const combined = [{ id: 4, state: 'open' }, { id: 7, state: 'closed' }, { id: 2, state: 'open' }]
          .filter(i => matches(i, { labels: [] }, f)).map(i => i.id);

        console.log(JSON.stringify({ activity, newest, number, unchanged, refreshed, first, def, restored, other, corrupt, unavailable, noStorage, saveOk, line, lineStep, combined }));
        """;

    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    private static JsonElement? RunNode()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-sort-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "taskdetails.js", "markdown.js","ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "stepnames.js", "taskquestions.js", "nextbar.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static int[] Ints(JsonElement r, string name) => r.GetProperty(name).EnumerateArray().Select(x => x.GetInt32()).ToArray();

    [Fact]
    public void Activity_sort_orders_running_waiting_queued_other_finished_failed()
    {
        if (RunNode() is not { } r) return;
        // running: 7 (newer job) then 4; waiting: 6 (action due), 8 (needs person); queued: 2; not started: none left besides;
        // finished newest first: 5 then 1; failed: 3
        Assert.Equal([7, 4, 8, 6, 2, 5, 1, 3], Ints(r, "activity"));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Ints(r, "unchanged"));
    }

    [Fact]
    public void Newest_and_task_number_sorts()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal([8, 7, 6, 5, 4, 3, 2, 1], Ints(r, "newest"));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Ints(r, "number"));
    }

    [Fact]
    public void Refresh_keeps_order_drops_removed_and_appends_new()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal([7, 6, 2, 9, 10], Ints(r, "refreshed"));
        Assert.Equal([3, 1, 2], Ints(r, "first"));
    }

    [Fact]
    public void Sort_choice_is_remembered_and_bad_values_fall_back_to_activity()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("activity", r.GetProperty("def").GetString());
        Assert.Equal("newest", r.GetProperty("restored").GetString());
        Assert.Equal("activity", r.GetProperty("other").GetString());
        Assert.Equal("activity", r.GetProperty("corrupt").GetString());
        Assert.Equal("activity", r.GetProperty("unavailable").GetString());
        Assert.Equal("activity", r.GetProperty("noStorage").GetString());
        Assert.True(r.GetProperty("saveOk").GetBoolean());
    }

    [Fact]
    public void Running_row_shows_step_and_time_and_filter_combines()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("Build · 5 min", r.GetProperty("line").GetString());
        Assert.Equal("Gate · 1 min", r.GetProperty("lineStep").GetString());
        Assert.Equal([4], Ints(r, "combined"));
    }

    [Fact]
    public void Page_resorts_only_on_load_or_sort_and_css_has_the_new_styles()
    {
        var js = File.ReadAllText(Wwwroot("js/pipeline.js"));
        Assert.Contains("order = stableOrder(order, sortedIds)", js);
        Assert.Contains("const resort = () => { order = null;", js);
        // The column headers sort the table (D-055); the old sort menu is gone.
        Assert.Contains("sortHeader({ columns: TABLE_COLUMNS", js);
        Assert.DoesNotContain("sortControl(", js);
        var css = File.ReadAllText(Wwwroot("app.css"));
        Assert.Contains(".plist .sort-head, .plist .prow.g { grid-template-columns: minmax(0, 1fr) 240px 70px; }", css);
    }
}
