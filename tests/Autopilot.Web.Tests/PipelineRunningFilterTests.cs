using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Part 2 of merging Runs into Pipeline: the 'Running now' filter toggle, remembered per project in localStorage.
/// The helpers run in Node with a tiny fake DOM (skipped when Node is missing).
/// </summary>
public sealed class PipelineRunningFilterTests
{
    private const string FakeApi = "export const get = () => {}; export const post = () => {}; export const put = () => {};\n";

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.set = new Set(); this.kids = []; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.set = new Set(String(v).split(' ').filter(Boolean)); }
          get classList() { const s = this.set; return { toggle: (c, on) => (on ? s.add(c) : s.delete(c)), contains: c => s.has(c) }; }
          append(...k) { this.kids.push(...k); }
        }
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }) };
        const { readRunning, saveRunning, runningToggle, matches, initialRunning } = await import('./pipeline.js');
        const mem = () => { const m = new Map(); return { getItem: k => (m.has(k) ? m.get(k) : null), setItem: (k, v) => m.set(k, v), m }; };
        const throwing = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); } };

        const s = mem();
        const defaultOff = readRunning('a', s);
        saveRunning('a', true, s);
        const restoredA = readRunning('a', s), otherProject = readRunning('b', s);
        saveRunning('a', false, s);
        const afterOff = readRunning('a', s);
        s.setItem('autopilot.pipeline.running.c', 'garbage');
        const invalid = readRunning('c', s);
        let storageOk = true;
        try { saveRunning('a', true, throwing); } catch { storageOk = false; }
        const unavailable = readRunning('a', throwing), noStorage = readRunning('a', null);

        // toggle: state shown, click flips filter, saves and repaints
        const filters = { running: false };
        let repaints = 0;
        const btn = runningToggle('a', filters, () => repaints++);
        const before = btn.attrs['aria-pressed'];
        const prev = globalThis.localStorage;
        globalThis.localStorage = s;
        btn.listeners.click();
        const afterOn = { pressed: btn.attrs['aria-pressed'], on: btn.classList.contains('on'), filter: filters.running, saved: readRunning('a', s), repaints };
        btn.listeners.click();
        const afterOff2 = { pressed: btn.attrs['aria-pressed'], filter: filters.running, saved: readRunning('a', s) };
        const hinted = runningToggle('a', { running: true }, () => {}).attrs['aria-pressed'];

        const h1 = mem(); h1.setItem('autopilot.pipeline.running.a', '1');
        const h0 = mem(); h0.setItem('autopilot.pipeline.running.a', 'garbage');
        const init = {
          hintOn: initialRunning(['running'], 'a', mem()),
          hintOverridesSavedOff: initialRunning(['running'], 'a', h0),
          savedOn: initialRunning([], 'a', h1),
          savedOnUndefinedRest: initialRunning(undefined, 'a', h1),
          noHintNothingSaved: initialRunning([], 'a', mem()),
          invalid: initialRunning([], 'a', h0),
          otherHintInvalid: initialRunning(['other'], 'a', h0),
          unavailable: initialRunning([], 'a', throwing),
        };

        const items = [{ id: 1 }, { id: 2 }, { id: 3 }];
        const active = new Set(['2']);
        const c = { labels: [] };
        const ids = f => items.filter(i => matches(i, c, f)).map(i => i.id);
        console.log(JSON.stringify({ defaultOff, restoredA, otherProject, afterOff, invalid, storageOk, unavailable, noStorage,
          before, afterOn, afterOff2, hinted, init, on: ids({ running: true, active }), off: ids({ running: false, active }) }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-running-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Toggle_shows_its_state_and_flips_the_filter_saves_and_repaints()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("false", r.GetProperty("before").GetString());
        var on = r.GetProperty("afterOn");
        Assert.Equal("true", on.GetProperty("pressed").GetString());
        Assert.True(on.GetProperty("on").GetBoolean());
        Assert.True(on.GetProperty("filter").GetBoolean());
        Assert.True(on.GetProperty("saved").GetBoolean());
        Assert.Equal(1, on.GetProperty("repaints").GetInt32());
        var off = r.GetProperty("afterOff2");
        Assert.Equal("false", off.GetProperty("pressed").GetString());
        Assert.False(off.GetProperty("filter").GetBoolean());
        Assert.False(off.GetProperty("saved").GetBoolean());
        Assert.Equal("true", r.GetProperty("hinted").GetString());
    }

    [Fact]
    public void Choice_is_saved_per_project_and_restored()
    {
        if (RunNode() is not { } r) return;
        Assert.False(r.GetProperty("defaultOff").GetBoolean());
        Assert.True(r.GetProperty("restoredA").GetBoolean());
        Assert.False(r.GetProperty("otherProject").GetBoolean());
        Assert.False(r.GetProperty("afterOff").GetBoolean());
    }

    [Fact]
    public void Invalid_value_or_unavailable_storage_defaults_to_off_without_throwing()
    {
        if (RunNode() is not { } r) return;
        Assert.False(r.GetProperty("invalid").GetBoolean());
        Assert.True(r.GetProperty("storageOk").GetBoolean());
        Assert.False(r.GetProperty("unavailable").GetBoolean());
        Assert.False(r.GetProperty("noStorage").GetBoolean());
    }

    [Fact]
    public void Filter_on_shows_only_active_items_and_off_shows_all()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal([2], r.GetProperty("on").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([1, 2, 3], r.GetProperty("off").EnumerateArray().Select(x => x.GetInt32()));
    }

    [Fact]
    public void Url_hint_turns_the_filter_on_and_the_toggle_is_in_the_filter_bar()
    {
        if (RunNode() is { } r)
        {
            var init = r.GetProperty("init");
            Assert.True(init.GetProperty("hintOn").GetBoolean());
            Assert.True(init.GetProperty("hintOverridesSavedOff").GetBoolean());
            Assert.True(init.GetProperty("savedOn").GetBoolean());
            Assert.True(init.GetProperty("savedOnUndefinedRest").GetBoolean());
            Assert.False(init.GetProperty("noHintNothingSaved").GetBoolean());
            Assert.False(init.GetProperty("invalid").GetBoolean());
            Assert.False(init.GetProperty("otherHintInvalid").GetBoolean());
            Assert.False(init.GetProperty("unavailable").GetBoolean());
        }

        var js = File.ReadAllText(Wwwroot("js/pipeline.js"));
        Assert.Contains("running: initialRunning(rest, key)", js);
        Assert.Contains(".toggle-pill[aria-pressed=\"true\"]", File.ReadAllText(Wwwroot("app.css")));
        Assert.Contains("runningToggle(key, filters, repaint)", js);
        Assert.Contains("runningToggle(key, filters, () => repaint())", js);
        Assert.Contains("pipelineHref", File.ReadAllText(Wwwroot("js/pipelinelink.js")));
    }
}
