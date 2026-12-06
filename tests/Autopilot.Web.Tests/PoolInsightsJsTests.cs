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
          addEventListener() {}
          set className(v) { this.cls = String(v); }
          get className() { return this.cls || ''; }
          append(...k) { this.kids.push(...k); }
          replaceChildren() { this.kids = []; }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }) };
        const { insightsPanel, money, tokens, costText } = await import('./poolinsights.js');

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
        console.log(JSON.stringify({
          money: [money(0), money(0.004), money(1.234)],
          tokens: [tokens(950), tokens(12500), tokens(4500000)],
          cost: [costText(line('x', 1, 1, 2)), costText(line('x', 2, 1, 2, 1))],
          total: text(find(panel, e => e.attrs['data-part'] === 'insights-total')[0]),
          groups: find(panel, e => e.attrs['data-group']).map(e => e.attrs['data-group']),
          taskRows: find(panel, e => e.attrs['data-group'] === 'By task')[0].kids.length && text(find(panel, e => e.attrs['data-group'] === 'By task')[0]),
          emptyText: text(find(empty, e => e.attrs['data-part'] === 'insights-empty')[0]),
          emptyGroups: find(empty, e => e.attrs['data-group']).length,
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
            foreach (var name in new[] { "poolinsights.js", "dom.js" })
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
}
