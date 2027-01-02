using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Part 4 of merging Runs into Pipeline: the run log link and the decision action in the detail panel, and the moved links.
/// Since task 853 the decision ("I merged it", "I rejected it" in ⋯) is on the next-step bar, only while a draft waits.
/// The panel code runs in Node with a tiny fake DOM (skipped when Node is missing).
/// </summary>
public sealed class PipelineRunPanelTests
{
    private const string FakeApi = """
        export const calls = [];
        export const get = () => {};
        export const put = () => {};
        export const post = async (url, body) => { calls.push({ url, body }); return {}; };
        """;

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.set = new Set(); this.kids = []; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.set = new Set(String(v).split(' ').filter(Boolean)); }
          get classList() { const s = this.set; return { toggle: (c, on) => (on ? s.add(c) : s.delete(c)), contains: c => s.has(c) }; }
          append(...k) { this.kids.push(...k); }
          replaceChildren(...k) { this.kids = k; }
          remove() {}
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e.attrs && pred(e)) out.push(e); (e.kids || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        const toasts = new FakeEl('div');
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: () => toasts };
        const { detailPanel, taskFromRest } = await import('./pipeline.js');
        const api = await import('./api.js');

        const card = { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [] };
        let reloads = 0;
        const panel = lastRun => detailPanel('my key', { id: 5, title: 't', lastRun }, card, { tab: 'progress' }, () => {}, [], async () => { reloads++; });
        const view = p => ({
          link: find(p, e => e.attrs['data-action'] === 'gate-report').map(e => text(find(e, x => x.tag === 'summary')[0])),
          merged: find(p, e => e.attrs['data-action'] === 'decide-merged').map(text),
          rejected: find(p, e => e.attrs['data-action'] === 'decide-rejected').map(text),
          decision: find(p, e => e.attrs['data-row'] === 'decision').map(text),
        });
        const none = view(panel(null));
        const pending = panel({ id: 'r1', gateVerdict: 'passed', humanDecision: null });
        const noVerdict = view(panel({ id: 'r2', gateVerdict: null, humanDecision: null }));
        const decided = view(panel({ id: 'r3', gateVerdict: 'passed', humanDecision: 'merged' }));
        const pendingView = view(pending);

        await find(pending, e => e.attrs['data-action'] === 'decide-merged')[0].listeners.click();
        await find(pending, e => e.attrs['data-action'] === 'decide-rejected')[0].listeners.click();

        console.log(JSON.stringify({ none, pendingView, noVerdict, decided, calls: api.calls, reloads, toast: toasts.kids.map(text),
          rest: [taskFromRest(['5']), taskFromRest(['running']), taskFromRest(['job', 'x']), taskFromRest([])] }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-runpanel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "taskdetails.js", "markdown.js","ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "stepnames.js", "taskquestions.js", "nextbar.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, WorkingDirectory = work };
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

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void Panel_links_to_the_run_log_of_the_last_run_and_shows_nothing_without_a_run()
    {
        if (RunNode() is not { } r) return;
        // D-056: the panel folds the run's gate report in place of the link to the Runs page.
        var gate = Assert.Single(Strings(r.GetProperty("pendingView").GetProperty("link")));
        Assert.StartsWith("Gate", gate);
        Assert.Contains("run #r1", gate);
        Assert.Contains("passed", gate);
        Assert.Empty(r.GetProperty("none").GetProperty("link").EnumerateArray());
        Assert.Empty(r.GetProperty("none").GetProperty("merged").EnumerateArray());
        Assert.Empty(r.GetProperty("none").GetProperty("rejected").EnumerateArray());
    }

    [Fact]
    public void The_decision_is_offered_only_while_a_draft_waits_I_merged_it_blue_and_I_rejected_it_in_the_menu()
    {
        if (RunNode() is not { } r) return;
        var v = r.GetProperty("pendingView");
        Assert.Equal(["I merged it"], Strings(v.GetProperty("merged")));
        Assert.Equal(["I rejected it"], Strings(v.GetProperty("rejected")));
        Assert.Empty(v.GetProperty("decision").EnumerateArray());
        // A run that did not reach the gate is no draft: no decision (it was offered there before task 853).
        var nv = r.GetProperty("noVerdict");
        Assert.Empty(nv.GetProperty("merged").EnumerateArray());
        Assert.Empty(nv.GetProperty("rejected").EnumerateArray());
        Assert.Empty(nv.GetProperty("decision").EnumerateArray());
    }

    [Fact]
    public void A_recorded_decision_shows_as_text_and_offers_no_decision_again()
    {
        if (RunNode() is not { } r) return;
        var d = r.GetProperty("decided");
        Assert.Equal(["Decision: merged by a person"], Strings(d.GetProperty("decision")));
        Assert.Empty(d.GetProperty("merged").EnumerateArray());
        Assert.Empty(d.GetProperty("rejected").EnumerateArray());
    }

    [Fact]
    public void Decision_buttons_post_the_decision_toast_and_reload()
    {
        if (RunNode() is not { } r) return;
        var calls = r.GetProperty("calls").EnumerateArray().ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal("/projects/my%20key/runs/r1/decision", calls[0].GetProperty("url").GetString());
        Assert.Equal("merged", calls[0].GetProperty("body").GetProperty("decision").GetString());
        Assert.Equal("rejected", calls[1].GetProperty("body").GetProperty("decision").GetString());
        Assert.Equal(2, r.GetProperty("reloads").GetInt32());
        Assert.Equal(["Recorded.", "Recorded."], Strings(r.GetProperty("toast")));
    }

    [Fact]
    public void Pipeline_address_with_a_task_id_selects_that_task()
    {
        if (RunNode() is not { } r) return;
        var rest = r.GetProperty("rest").EnumerateArray().ToArray();
        Assert.Equal("5", rest[0].GetString());
        Assert.All(rest.Skip(1), x => Assert.Equal(JsonValueKind.Null, x.ValueKind));
    }

    [Fact]
    public void Pool_projects_and_tasks_links_point_to_pipeline_not_the_runs_list()
    {
        var pool = File.ReadAllText(Wwwroot("js/pool.js"));
        // The header menu with Add tasks / Open the Pipeline was removed (owner, 2 Dec): the tabs already do that.
        Assert.DoesNotContain("'More pool actions'", pool);
        Assert.Contains("href: pipelineTaskHref(key, s.id)", pool);
        Assert.DoesNotContain("}/runs`", pool);
        var projects = File.ReadAllText(Wwwroot("js/projects.js"));
        Assert.Contains("href: pipelineHref(p.key, false) }, 'Runs'", projects);
        Assert.DoesNotContain("}/runs` }", projects);
        var tasks = File.ReadAllText(Wwwroot("js/tasks.js"));
        Assert.DoesNotContain("/runs/", tasks); // #572: the old Runs pages are going away; the Task tab does not link to them
        Assert.DoesNotContain("pipelineTaskHref", tasks);
        Assert.Contains("`#/p/${encodeURIComponent(key)}/pipeline/${encodeURIComponent(id)}`", File.ReadAllText(Wwwroot("js/pipelinelink.js")));
    }
}
