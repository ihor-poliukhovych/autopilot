using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Part 3 of merging Runs into Pipeline: the background job section in the Pipeline detail panel. Its Stop moved to the
/// next-step bar (task 853): the section keeps the job's facts and log, the bar stops the job.
/// The code runs in Node with a tiny fake DOM (skipped when Node is missing).
/// </summary>
public sealed class PipelineJobPanelTests
{
    private const string FakeApi = """
        export const calls = [];
        export const state = { fail: false };
        export const get = () => {};
        export const put = () => {};
        export const post = async url => { calls.push(url); if (state.fail) throw new Error('boom'); return {}; };
        """;

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.set = new Set(); this.kids = []; this.disabled = false; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.set = new Set(String(v).split(' ').filter(Boolean)); }
          get classList() { const s = this.set; return { toggle: (c, on) => (on ? s.add(c) : s.delete(c)), contains: c => s.has(c) }; }
          append(...k) { this.kids.push(...k); }
          replaceChildren(...k) { this.kids = k; }
          focus() {}
          remove() {}
          close() {}
          showModal() { // the person confirms: click the last button (the confirm one)
            const buttons = []; const walk = e => { if (e.tag === 'button') buttons.push(e); (e.kids || []).forEach(walk); };
            walk(this); if (globalThis.confirmDialog) buttons[buttons.length - 1].listeners.click(); else buttons[0].listeners.click();
          }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e.attrs && pred(e)) out.push(e); (e.kids || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        const dialog = new FakeEl('dialog'), toasts = new FakeEl('div');
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: id => (id === 'dialog' ? dialog : toasts) };
        const { jobSection, jobsForTask, detailPanel, stop } = await import('./pipeline.js');
        const api = await import('./api.js');

        const active = { job: { id: 'job-7', workItemId: 5, isActive: true, status: 'running', step: 'Implement', startedAt: new Date().toISOString() }, logTail: 'compiling...' };
        const section = jobSection('proj one', active, async () => {});
        const card0 = { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [] };
        const barStop = detailPanel('proj one', { id: 5, title: 't' }, card0, { tab: 'progress' }, () => {}, [active], async () => {});
        const stopBtn = find(barStop, e => e.attrs['data-part'] === 'next-bar').flatMap(b => find(b, e => e.attrs['data-action'] === 'stop'))[0];
        const shown = section ? {
          id: text(find(section, e => e.attrs['data-row'] === 'job-id')[0]),
          step: text(find(section, e => e.attrs['data-row'] === 'job-step')[0]),
          started: text(find(section, e => e.attrs['data-row'] === 'job-started')[0]),
          log: text(find(section, e => e.attrs['data-row'] === 'job-log')[0]),
          sectionStops: find(section, e => e.attrs['data-action'] === 'stop-job').length,
        } : null;
        const noEntry = jobSection('p', undefined, () => {});
        const finished = jobSection('p', { job: { id: 'j', workItemId: 5, isActive: false, status: 'succeeded' }, logTail: 'x' }, () => {});
        const finishedStops = find(finished, e => e.attrs['data-action'] === 'stop-job').length;
        const noStep = jobSection('p', { job: { id: 'j2', workItemId: 1, isActive: true, status: 'queued', createdAt: new Date().toISOString() }, logTail: '' }, () => {});
        const statusShown = text(find(noStep, e => e.attrs['data-row'] === 'job-step')[0]);

        // The detail panel picks every job of the selected task by workItemId
        const second = { job: { id: 'job-8', workItemId: 5, isActive: false, status: 'succeeded' }, logTail: '' };
        const other = { job: { id: 'job-9', workItemId: 6, isActive: true, status: 'running', step: 'Test' }, logTail: '' };
        const all = [active, other, second];
        const card = { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [] };
        const panelFor = id => detailPanel('proj one',{ id, title: 't' }, card, { tab: 'progress' }, () => {}, all, () => {});
        const ids = p => find(p, e => e.attrs['data-row'] === 'job-id').map(text);
        const stopsIn = p => find(p, e => e.attrs['data-action'] === 'stop-job' || e.attrs['data-action'] === 'stop').length;
        const p5 = panelFor(5), p6 = panelFor(6), p7 = panelFor(7);
        // D-087: Stop is on the next-step bar of the panel, not in the job section.
        const stopBtn = find(p5, e => e.attrs['data-action'] === 'stop-job')[0];
        shown.stopText = text(stopBtn);
        const panel = { forTask: jobsForTask(all, '5').map(e => e.job.id), ids5: ids(p5), stops5: stopsIn(p5), ids6: ids(p6), ids7: ids(p7),
          none7: find(p7, e => e.attrs['data-part'] === 'jobs').length };

        // Stop button: confirm, POST to the right URL, toast, reload
        let reloads = 0;
        globalThis.confirmDialog = true;
        await stop(new FakeEl('button'), 'proj one', active.job, async () => { reloads++; });
        const okCalls = [...api.calls], okToast = toasts.kids.map(text), okReloads = reloads;
        // Cancelled: no call
        api.calls.length = 0; toasts.kids = []; globalThis.confirmDialog = false;
        await stop(new FakeEl('button'), 'proj one', active.job, async () => { reloads++; });
        const cancelCalls = [...api.calls], cancelReloads = reloads;
        // Error: error toast, no reload
        globalThis.confirmDialog = true; api.state.fail = true; toasts.kids = [];
        await stop(new FakeEl('button'), 'proj one', active.job, async () => { reloads++; });
        const errToast = toasts.kids.map(e => ({ text: text(e), bad: e.set.has('bad') })), errReloads = reloads;
        // The bar's Stop of a job asks the same way and posts to the same address
        api.state.fail = false; api.calls.length = 0;
        await stopBtn.listeners.click({ currentTarget: new FakeEl('button') });
        const wiredCalls = [...api.calls];

        console.log(JSON.stringify({ shown, noEntry: noEntry === null, finishedStops, finishedShown: finished !== null, panel, statusShown,
          okCalls, okToast, okReloads, cancelCalls, cancelReloads, errToast, errReloads, wiredCalls }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-jobpanel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "taskquestions.js", "nextbar.js" })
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
    public void Job_section_shows_id_step_start_time_and_latest_output_with_an_active_job()
    {
        if (RunNode() is not { } r) return;
        var shown = r.GetProperty("shown");
        Assert.Equal("job-7", shown.GetProperty("id").GetString());
        Assert.Equal("Implement", shown.GetProperty("step").GetString());
        Assert.Contains("started", shown.GetProperty("started").GetString());
        Assert.Equal("compiling...", shown.GetProperty("log").GetString());
        Assert.Equal("Stop", shown.GetProperty("stopText").GetString());
        Assert.Equal("queued", r.GetProperty("statusShown").GetString());
    }

    [Fact]
    public void Job_section_is_hidden_without_a_job_and_a_finished_job_has_no_stop_button()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("noEntry").GetBoolean());
        Assert.True(r.GetProperty("finishedShown").GetBoolean());
        Assert.Equal(0, r.GetProperty("finishedStops").GetInt32());
    }

    [Fact]
    public void Detail_panel_lists_every_job_of_the_selected_task_by_work_item_id()
    {
        if (RunNode() is not { } r) return;
        var panel = r.GetProperty("panel");
        Assert.Equal(["job-7", "job-8"], panel.GetProperty("forTask").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["job-7", "job-8"], panel.GetProperty("ids5").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, panel.GetProperty("stops5").GetInt32());
        Assert.Equal(["job-9"], panel.GetProperty("ids6").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(panel.GetProperty("ids7").EnumerateArray());
        Assert.Equal(0, panel.GetProperty("none7").GetInt32());
    }

    [Fact]
    public void Stop_confirms_then_posts_to_the_job_stop_url_and_toasts()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["/projects/proj%20one/jobs/job-7/stop"], r.GetProperty("okCalls").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Stopped."], r.GetProperty("okToast").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, r.GetProperty("okReloads").GetInt32());
        Assert.Empty(r.GetProperty("cancelCalls").EnumerateArray());
        Assert.Equal(1, r.GetProperty("cancelReloads").GetInt32());
        Assert.Equal(["/projects/proj%20one/jobs/job-7/stop"], r.GetProperty("wiredCalls").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Stop_failure_shows_an_error_toast_and_does_not_reload()
    {
        if (RunNode() is not { } r) return;
        var toast = Assert.Single(r.GetProperty("errToast").EnumerateArray());
        Assert.Equal("boom", toast.GetProperty("text").GetString());
        Assert.True(toast.GetProperty("bad").GetBoolean());
        Assert.Equal(1, r.GetProperty("errReloads").GetInt32());
    }

    [Fact]
    public void The_job_section_has_no_Stop_and_the_bar_stops_the_job()
    {
        var pipeline = File.ReadAllText(Wwwroot("js/pipeline.js"));
        Assert.Contains("export async function stop(", pipeline);
        Assert.DoesNotContain("'stop-job'", pipeline);
        Assert.Contains("/jobs/${encodeURIComponent(ctx.job.id)}/stop", File.ReadAllText(Wwwroot("js/nextbar.js")));
    }
}
