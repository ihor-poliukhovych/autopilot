using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The Insights panel of the Pool page runs in Node with a tiny fake DOM (skipped when Node is missing), task 217.</summary>
public sealed class PoolInsightsJsTests
{
    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.kids = []; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { (this.l ||= {})[t] = f; }
          fire(t, ev = {}) { return this.l?.[t]?.(ev); }
          focus() { globalThis.focused = this; }
          set className(v) { this.cls = String(v); }
          get className() { return this.cls || ''; }
          append(...k) { this.kids.push(...k); }
          replaceChildren() { this.kids = []; }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }) };
        const { insightsPanel, money, tokens, costText, funnelSection } = await import('./poolinsights.js');

        const line = (key, calls, tok, cost, without = 0) => ({ key, calls, tokens: tok, costUsd: cost, callsWithoutCost: without, last: null });
        const full = {
          total: line('total', 3, 12500, 1.5, 1),
          tasks: [line('7', 2, 10000, 1.25), line('8', 1, 2500, 0.25, 1)],
          models: [line('opus', 2, 10000, 1.4), line('unknown', 1, 2500, 0.1, 1)],
          roles: [line('implementer', 3, 12500, 1.5)],
          poolRuns: [line('abcdef123456', 3, 12500, 1.5)],
        };
        const panel = insightsPanel(full);
        const empty = insightsPanel({ total: line('total', 0, 0, 0), tasks: [], models: [], roles: [], poolRuns: [] });
        const cnt = (n, ids = []) => ({ count: n, taskIds: ids });
        const val = (v, ids) => ({ value: v, taskIds: ids });
        const emptyWeek = week => ({ week, triaged: cnt(0), agentReady: cnt(0), agentReadyShare: null, firstRuns: cnt(0), firstRunsPublished: cnt(0), firstRunShare: null,
          runsPerTaskMedian: null, runsPerTaskWorst: null, gateRuns: cnt(0), gatePassed: cnt(0), gatePassShare: null, decided: cnt(0), agreed: cnt(0), agreeShare: null,
          mergeHoursMedian: null, mergeHoursWorst: null });
        const week0 = { ...emptyWeek('2026-12-07'), triaged: cnt(3, ['7', '8', '9']), agentReady: cnt(1, ['7']), agentReadyShare: 1 / 3,
          firstRuns: cnt(2, ['7', '8']), firstRunsPublished: cnt(1, ['7']), firstRunShare: 0.5, runsPerTaskMedian: val(3, ['7', '8']), runsPerTaskWorst: val(6, ['8']),
          mergeHoursMedian: val(19, ['7']), mergeHoursWorst: val(58, ['8']) };
        const funnel = { hasData: true, titles: { 7: 'Sort the list' }, reasons: [{ reason: 'Build failed in N files', count: 2, taskIds: ['7', '8'] }], weeks: [week0, emptyWeek('2026-11-30')] };
        const loaded = [];
        const ctx = { key: 'demo', load: async n => { loaded.push(n); if (n === 12) throw new Error('boom'); return { ...funnel, weeks: [...funnel.weeks, emptyWeek('2026-11-23')] }; } };
        const withFunnel = insightsPanel({ ...full, quality: [{ id: 'restarts', title: 'Restarts', definition: 'd', threshold: null, available: true, warn: false, trend: [], values: [] }], funnel }, ctx);
        const block = find(withFunnel, e => e.attrs['data-part'] === 'insights-funnel')[0];
        const row = id => find(block, e => e.attrs['data-row'] === id)[0];
        const buttonsIn = e => find(e, x => x.tag === 'button');
        const tick = () => new Promise(r => setTimeout(r, 0));
        const funnelResult = await (async () => {
          const order = withFunnel.kids.map(k => k.attrs['data-part']).filter(Boolean);
          const rows = ['triaged', 'ready', 'first', 'runs', 'gate', 'agree', 'merge'].map(id => text(row(id)));
          const na = find(row('gate'), e => e.attrs['data-part'] === 'funnel-na')[0];
          const zeroCellButtons = buttonsIn(row('triaged')).length;
          const opener = buttonsIn(row('triaged'))[0];
          opener.fire('click');
          const list = () => find(block, e => e.attrs['data-part'] === 'funnel-tasks')[0];
          const open = { text: text(list()), links: find(list(), e => e.tag === 'a').map(a => a.attrs.href), expanded: buttonsIn(row('triaged'))[0].attrs['aria-expanded'] };
          list().fire('keydown', { key: 'Escape' });
          const closed = !list();
          const reasonButton = buttonsIn(find(block, e => e.attrs['data-part'] === 'funnel-reasons')[0])[0];
          const segs = () => find(block, e => e.cls === 'bt-seg')[0].kids;
          segs()[1].fire('click');
          await tick();
          const eight = find(block, e => e.tag === 'th' && e.attrs.scope === 'col').length;
          segs()[2].fire('click');
          await tick();
          const errorLine = find(block, e => e.attrs.role === 'alert')[0];
          const keptWeeks = segs().filter(s => s.attrs['aria-pressed'] === 'true').map(s => text(s));
          const empty = funnelSection({ hasData: false, weeks: [emptyWeek('2026-12-07')], reasons: [] }, { key: 'demo', weeks: 4 });
          return {
            order, rows, naLabel: na.attrs['aria-label'], naTitle: na.attrs.title, naText: text(na), zeroCellButtons,
            open, closed, reasonText: text(reasonButton), eight, loaded,
            error: text(errorLine), errorButtons: buttonsIn(errorLine).map(b => text(b)), keptWeeks,
            emptyText: text(find(empty, e => e.attrs['data-part'] === 'funnel-empty')[0]), emptyTable: find(empty, e => e.tag === 'table').length,
            noFunnel: funnelSection(undefined) === null,
          };
        })();
        console.log(JSON.stringify({
          funnel: funnelResult,
          money: [money(0), money(0.004), money(1.234)],
          tokens: [tokens(950), tokens(12500), tokens(4500000)],
          cost: [costText(line('x', 1, 1, 2)), costText(line('x', 2, 1, 2, 1))],
          total: text(find(panel, e => e.attrs['data-part'] === 'insights-total')[0]),
          groups: find(panel, e => e.attrs['data-group']).map(e => e.attrs['data-group']),
          taskRows: find(panel, e => e.attrs['data-group'] === 'By task')[0].kids.length && text(find(panel, e => e.attrs['data-group'] === 'By task')[0]),
          emptyText: text(find(empty, e => e.attrs['data-part'] === 'insights-empty')[0]),
          emptyGroups: find(empty, e => e.attrs['data-group']).length,
          quality: (() => {
            const m = (id, title, over) => ({ id, title, definition: `def of ${id}`, threshold: 'Warns above 1.', available: true, warn: false, trend: [], values: [{ key: 'v', label: 'Value', value: 5, unit: 'h' }], ...over });
            const q = insightsPanel({ ...full, quality: [
              m('waiting-for-person', 'Waiting for a person', { warn: true }),
              m('restarts', 'Restarts', { values: [{ key: 's', label: 'Restarted', value: 12.4, unit: '%' }] }),
              m('cost-per-merged-task', 'Cost per merged task', { available: false, values: [{ key: 'median', label: 'Median', value: null, unit: 'usd' }] }),
              m('merged-per-week', 'Merged tasks per week', { threshold: null, trend: [{ week: '2026-11-30', count: 3 }] }),
            ] });
            const card = id => find(q, e => e.attrs['data-metric'] === id)[0];
            const part = (id, p) => text(find(card(id), e => e.attrs['data-part'] === p)[0]);
            return {
              states: ['waiting-for-person', 'restarts', 'cost-per-merged-task'].map(id => card(id).attrs['data-state']),
              warnFlag: find(card('waiting-for-person'), e => e.attrs['data-part'] === 'quality-warn').length,
              okFlag: find(card('restarts'), e => e.attrs['data-part'] === 'quality-warn').length,
              naText: part('cost-per-merged-task', 'quality-na'),
              naHasZero: text(card('cost-per-merged-task')).includes('$0'),
              definition: part('restarts', 'quality-definition'),
              threshold: part('restarts', 'quality-threshold'),
              value: text(find(card('restarts'), e => e.attrs['data-value'] === 's')[0]),
              trendThreshold: part('merged-per-week', 'quality-threshold'),
              trend: part('merged-per-week', 'quality-trend'),
              withoutQuality: find(panel, e => e.attrs['data-part'] === 'insights-quality').length,
            };
          })(),
        }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-insights-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "poolinsights.js", "dom.js", "buttons.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, WorkingDirectory = work };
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

    [Fact]
    public void Numbers_read_short_and_a_call_without_a_cost_is_starred()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["$0.00", "<$0.01", "$1.23"], r.GetProperty("money").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["950", "12.5k", "4.5M"], r.GetProperty("tokens").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["$2.00", "$2.00*"], r.GetProperty("cost").EnumerateArray().Select(x => x.GetString()!));
    }

    [Fact]
    public void The_panel_shows_the_total_and_one_table_per_group_and_an_empty_project_says_so()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("3 agent calls · 12.5k tokens · $1.50*", r.GetProperty("total").GetString());
        Assert.Equal(["By task", "By model", "By role", "By pool run"], r.GetProperty("groups").EnumerateArray().Select(x => x.GetString()!));
        Assert.Contains("#7", r.GetProperty("taskRows").GetString());
        Assert.Equal("No agent has run in this project yet.", r.GetProperty("emptyText").GetString());
        Assert.Equal(0, r.GetProperty("emptyGroups").GetInt32());
    }

    [Fact]
    public void The_funnel_block_sits_between_quality_and_totals_shows_dashes_for_null_opens_task_links_and_says_when_it_is_empty_or_failed()
    {
        if (RunNode() is not { } r) return;
        var f = r.GetProperty("funnel");
        Assert.Equal(["insights-quality", "insights-funnel", "insights-total"], f.GetProperty("order").EnumerateArray().Select(x => x.GetString()!).Where(x => x.StartsWith("insights-")));
        var rows = f.GetProperty("rows").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Contains("Tasks triaged", rows[0]);
        Assert.Contains("of 3 · 33%", rows[1]);
        Assert.Contains("of 2 · 50%", rows[2]);
        Assert.Contains("3", rows[3]);
        Assert.Contains("6", rows[3]);
        Assert.Contains("19 h", rows[6]);
        Assert.Contains("2.4 d", rows[6]);
        Assert.Equal("not available", f.GetProperty("naLabel").GetString());
        Assert.Equal("No run reached the gate this week", f.GetProperty("naTitle").GetString());
        Assert.Equal("—", f.GetProperty("naText").GetString());
        Assert.Equal(1, f.GetProperty("zeroCellButtons").GetInt32());
        var open = f.GetProperty("open");
        Assert.Equal("true", open.GetProperty("expanded").GetString());
        Assert.Contains("3 tasks", open.GetProperty("text").GetString());
        Assert.Contains("Sort the list", open.GetProperty("text").GetString());
        Assert.Equal(["#/p/demo/tasks/7", "#/p/demo/tasks/8", "#/p/demo/tasks/9"], open.GetProperty("links").EnumerateArray().Select(x => x.GetString()!));
        Assert.True(f.GetProperty("closed").GetBoolean());
        Assert.Equal("2 runs", f.GetProperty("reasonText").GetString());
        Assert.Equal(4, f.GetProperty("eight").GetInt32());
        Assert.Equal([8, 12], f.GetProperty("loaded").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("Could not load 12 weeks: boom.Try again", f.GetProperty("error").GetString());
        Assert.Equal(["Try again"], f.GetProperty("errorButtons").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["8 weeks"], f.GetProperty("keptWeeks").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal("No task was triaged or run in this project in the last 4 weeks.", f.GetProperty("emptyText").GetString());
        Assert.Equal(0, f.GetProperty("emptyTable").GetInt32());
        Assert.True(f.GetProperty("noFunnel").GetBoolean());
    }

    [Fact]
    public void A_warned_metric_a_normal_one_and_a_metric_with_no_data_each_show_their_state_and_definition()
    {
        if (RunNode() is not { } r) return;
        var q = r.GetProperty("quality");
        Assert.Equal(["warn", "ok", "na"], q.GetProperty("states").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(1, q.GetProperty("warnFlag").GetInt32());
        Assert.Equal(0, q.GetProperty("okFlag").GetInt32());
        Assert.Equal("not available", q.GetProperty("naText").GetString());
        Assert.False(q.GetProperty("naHasZero").GetBoolean());
        Assert.Equal("def of restarts", q.GetProperty("definition").GetString());
        Assert.Equal("Warns above 1.", q.GetProperty("threshold").GetString());
        Assert.Equal("Restarted: 12%", q.GetProperty("value").GetString());
        Assert.Equal("No threshold: trend only.", q.GetProperty("trendThreshold").GetString());
        Assert.Equal("2026-11-30: 3", q.GetProperty("trend").GetString());
        Assert.Equal(0, q.GetProperty("withoutQuality").GetInt32());
    }
}
