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
        import { pipelineHref, pipelineLogHref, isOldRuns } from './pipelinelink.js';
        import { matches, logFromRest, taskFromRest } from './pipeline.js';
        const items = [{ id: 1 }, { id: 2 }, { id: 3 }];
        const active = new Set(['2']);
        const c = { labels: [] };
        console.log(JSON.stringify({
          busy: pipelineHref('my key', true),
          idle: pipelineHref('my key', false),
          runs: isOldRuns('runs'), run: isOldRuns('run'), pipeline: isOldRuns('pipeline'),
          running: items.filter(i => matches(i, c, { running: true, active })).map(i => i.id),
          all: items.filter(i => matches(i, c, { running: false, active })).map(i => i.id),
          noHint: items.filter(i => matches(i, c, {})).map(i => i.id),
          logHref: pipelineLogHref('my key', 7),
          logTask: taskFromRest(['7', 'log']),
          log: [logFromRest(['7', 'log']), logFromRest(['7']), logFromRest(['running', 'log']), logFromRest(['job', 'log']), logFromRest(['7', 'diff'])],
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
            foreach (var name in new[] { "pipelinelink.js", "pipeline.js", "release.js", "releasemodel.js", "dom.js", "taskdetails.js", "markdown.js","ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "stepnames.js", "taskquestions.js", "nextbar.js" })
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

    [Fact]
    public void Old_runs_and_run_addresses_redirect()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("runs").GetBoolean());
        Assert.True(r.GetProperty("run").GetBoolean());
        Assert.False(r.GetProperty("pipeline").GetBoolean());
    }

    [Fact]
    public void Router_sends_every_run_address_to_the_Pipeline_and_the_Runs_page_is_gone()
    {
        var app = File.ReadAllText(Wwwroot("js/app.js"));
        Assert.Contains("isOldRuns(r.tab)", app);
        Assert.Contains("location.replace(to)", app);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Wwwroot("js/app.js"))!, "runs.js"))); // D-056
    }

    [Fact]
    public void Run_active_pill_links_to_pipeline_running_when_busy_and_pipeline_when_idle()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("#/p/my%20key/pipeline/running", r.GetProperty("busy").GetString());
        Assert.Equal("#/p/my%20key/pipeline", r.GetProperty("idle").GetString());
        // task 662: the word of the header status box opens the Pool page; Pipeline links keep these addresses
        Assert.Contains("chip.href = poolHref(key)", File.ReadAllText(Wwwroot("js/headerstatus.js")));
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

    [Fact]
    public void The_live_log_address_opens_the_task_with_its_jobs_and_log()
    {
        // The Pool row's "Live log" (#858): #/p/<key>/pipeline/<id>/log selects the task and scrolls to its jobs once.
        if (RunNode() is not { } r) return;
        Assert.Equal("#/p/my%20key/pipeline/7/log", r.GetProperty("logHref").GetString());
        Assert.Equal("7", r.GetProperty("logTask").GetString());
        Assert.Equal([true, false, false, false, false], r.GetProperty("log").EnumerateArray().Select(e => e.GetBoolean()).ToArray());
    }
}
