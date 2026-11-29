using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real js/tasks.js in Node with a fake api (counts every call) and a tiny fake DOM (tests/Autopilot.Web.Tests/js/tasks-harness.mjs).
/// When Node is not installed the checks cannot run and each test returns without asserting.
/// </summary>
public sealed class TasksPageRequestTests
{
    private const string FakeApi = "export const get = (p) => globalThis.__api.get(p);\nexport const post = (p, b) => globalThis.__api.post(p, b);\nexport const put = (p, b) => globalThis.__api.put(p, b);\n";

    private static string Find(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine([dir.FullName, .. relative]);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(Path.Combine(relative));
    }

    private static JsonElement? Run(string scenario)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-tasks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            foreach (var name in new[] { "tasks.js", "taskedit.js", "taskedit-store.js", "taskedit-header.js", "taskedit-tabs.js", "taskedit-editor.js", "tree.js", "dom.js", "pipelinelink.js" })
                File.Copy(Find("src", "Autopilot.Web", "wwwroot", "js", name), Path.Combine(work, name));
            var harness = Path.Combine(work, "tasks-harness.mjs");
            File.Copy(Find("tests", "Autopilot.Web.Tests", "js", "tasks-harness.mjs"), harness);

            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
            foreach (var arg in new[] { harness, scenario, work }) info.ArgumentList.Add(arg);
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
    public void Opening_the_Tasks_page_sends_one_tree_request_and_one_list_request()
    {
        if (Run("visit") is not { } r) return;
        var open = r.GetProperty("afterOpen");
        Assert.Equal(1, open.GetProperty("lists").GetInt32());
        Assert.Equal(1, open.GetProperty("trees").GetInt32());
        var calls = open.GetProperty("calls").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("GET /tasks?pageSize=200&page=1", calls);
        Assert.Contains("GET /tasks/tree", calls);
    }

    [Fact]
    public void Opening_a_task_by_address_does_not_reload_the_list_or_the_tree()
    {
        if (Run("deeplink") is not { } r) return;
        Assert.Equal(1, r.GetProperty("lists").GetInt32());
        Assert.Equal(1, r.GetProperty("trees").GetInt32());
    }

    [Fact]
    public void Selecting_a_task_loads_its_detail_only_and_Refresh_reloads_the_list_once()
    {
        if (Run("visit") is not { } r) return;
        Assert.Equal(1, r.GetProperty("afterSelect").GetProperty("lists").GetInt32());
        Assert.Equal(1, r.GetProperty("afterSelect").GetProperty("trees").GetInt32());
        Assert.Equal(2, r.GetProperty("afterRefresh").GetProperty("lists").GetInt32());
        Assert.Equal(2, r.GetProperty("afterRefresh").GetProperty("trees").GetInt32());
    }

    [Fact]
    public void An_idle_page_starts_no_timer_and_leaves_nothing_running_after_it_is_closed()
    {
        if (Run("visit") is not { } r) return;
        Assert.Equal(0, r.GetProperty("timers").GetInt32());
    }

    [Fact]
    public void The_poll_runs_only_while_a_run_is_active_and_each_tick_sends_one_list_and_one_tree_request()
    {
        if (Run("poll") is not { } r) return;
        Assert.Equal(1, r.GetProperty("timers").GetInt32());
        Assert.Equal(5000, r.GetProperty("ms").GetInt32());
        Assert.Equal(1, r.GetProperty("before").GetProperty("lists").GetInt32());
        Assert.Equal(2, r.GetProperty("afterTick").GetProperty("lists").GetInt32());
        Assert.Equal(2, r.GetProperty("afterTick").GetProperty("trees").GetInt32());
        Assert.Equal(0, r.GetProperty("liveAfterEnd").GetInt32());
        Assert.Equal(0, r.GetProperty("liveAfterStop").GetInt32());
    }

    [Fact]
    public void An_active_triage_job_starts_the_poll_and_leaving_the_page_stops_it()
    {
        if (Run("triage-poll") is not { } r) return;
        Assert.Equal(1, r.GetProperty("live").GetInt32());
        Assert.Equal(0, r.GetProperty("liveAfterStop").GetInt32());
    }
}
