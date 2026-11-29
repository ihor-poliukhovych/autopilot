using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Part 1 of merging Runs into Pipeline: old Runs list links redirect, the Run active pill points at Pipeline filtered to running,
/// and #/p/key/pipeline/running keeps only items with an active job. The pure helpers run in Node (skipped when Node is missing).
/// </summary>
public sealed class RunsRedirectTests
{
    private const string FakeApi = "export const get = () => {}; export const post = () => {}; export const put = () => {};\n";

    private const string Script = """
        import { pipelineHref, isOldRunsList } from './pipelinelink.js';
        import { matches } from './pipeline.js';
        const items = [{ id: 1 }, { id: 2 }, { id: 3 }];
        const active = new Set(['2']);
        const c = { labels: [] };
        console.log(JSON.stringify({
          busy: pipelineHref('my key', true),
          idle: pipelineHref('my key', false),
          runs: isOldRunsList('runs', []), run: isOldRunsList('run', []),
          detail: isOldRunsList('runs', ['7']), pipeline: isOldRunsList('pipeline', []),
          running: items.filter(i => matches(i, c, { running: true, active })).map(i => i.id),
          all: items.filter(i => matches(i, c, { running: false, active })).map(i => i.id),
          noHint: items.filter(i => matches(i, c, {})).map(i => i.id),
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-runs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "pipelinelink.js", "pipeline.js", "dom.js", "ui.js", "pipeline-list.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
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
    public void Old_runs_and_run_links_redirect_but_run_detail_links_do_not()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("runs").GetBoolean());
        Assert.True(r.GetProperty("run").GetBoolean());
        Assert.False(r.GetProperty("detail").GetBoolean());
        Assert.False(r.GetProperty("pipeline").GetBoolean());
    }

    [Fact]
    public void Router_redirects_old_runs_links_to_pipeline_and_keeps_runs_js_and_the_detail_route()
    {
        var app = File.ReadAllText(Wwwroot("js/app.js"));
        Assert.Contains("isOldRunsList(r.tab, r.rest)", app);
        Assert.Contains("location.replace(`#/p/${encodeURIComponent(r.key)}/pipeline`)", app);
        Assert.Contains("const LEGACY = { runs: runs, run: runs", app);
        Assert.True(File.Exists(Wwwroot("js/runs.js")));
    }

    [Fact]
    public void Run_active_pill_links_to_pipeline_running_when_busy_and_pipeline_when_idle()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("#/p/my%20key/pipeline/running", r.GetProperty("busy").GetString());
        Assert.Equal("#/p/my%20key/pipeline", r.GetProperty("idle").GetString());
        Assert.Contains("statusChip.href = pipelineHref(r.key, d.status.busy)", File.ReadAllText(Wwwroot("js/app.js")));
    }

    [Fact]
    public void Project_card_links_to_the_running_pipeline_and_the_Tasks_page_leaves_the_run_chip_to_the_header()
    {
        Assert.Contains("href: pipelineHref(p.key, true)", File.ReadAllText(Wwwroot("js/projects.js")));
        // #572: the header's run chip is on every page, so the Tasks head no longer repeats it.
        Assert.DoesNotContain("tb-run", File.ReadAllText(Wwwroot("js/tasks.js")));
    }

    [Fact]
    public void Pipeline_running_url_shows_only_items_with_an_active_job_and_no_hint_shows_all()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal([2], r.GetProperty("running").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([1, 2, 3], r.GetProperty("all").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([1, 2, 3], r.GetProperty("noHint").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Contains("running: initialRunning(rest, key)", File.ReadAllText(Wwwroot("js/pipeline.js")));
    }
}
