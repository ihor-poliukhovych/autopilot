using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The in-page log viewer and the Open log link on the Pipeline tab (task 604, slice 2), run in Node on a fake DOM.</summary>
public sealed class LogViewerUiTests
{
    private const string Setup = """
        globalThis.setTimeout = () => 0;
        FakeEl.prototype.after = function (x) { this.next = x; };
        FakeEl.prototype.click = function () { globalThis.__clicked = this.attrs; };
        document.body = new FakeEl('body');
        const copied = [];
        Object.defineProperty(globalThis, 'navigator', { value: { clipboard: { writeText: async t => { copied.push(t); } } }, configurable: true });
        const settle = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); };
        const action = (root, name) => find(root, e => e.attrs['data-action'] === name)[0];

        """;

    private static JsonElement? Eval(string body)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-logview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), "export const get = u => globalThis.__get(u); export const post = () => {}; export const put = () => {};");
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "taskdetails.js", "markdown.js","needs.js", "ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "stepnames.js", "taskquestions.js", "nextbar.js", "logviewer.js" })
                File.Copy(WwwrootFiles.FullPath("js/" + name), Path.Combine(work, name));
            File.WriteAllText(Path.Combine(work, "check.mjs"), PipelineRunStepsTests.FakeDom + Setup + body);
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (System.ComponentModel.Win32Exception) { return null; }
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
    public void The_viewer_has_wrap_copy_copy_all_download_and_load_earlier()
    {
        var r = Eval("""
            const calls = [];
            globalThis.__get = async u => {
              calls.push(u);
              if (u.includes('/logs/files')) return { defaultPath: 'runs/7/1-implementer/claude-stderr.txt' };
              if (u.includes('before=')) return { text: 'EARLIER\n', start: 0, name: 'claude-stderr.txt' };
              return { text: 'LATE\n', start: 100, name: 'claude-stderr.txt' };
            };
            const { logViewer } = await import('./logviewer.js');
            const v = logViewer({ key: 'demo', taskId: '7', dir: 'runs/7/1-implementer', title: 'implementer round 1', time: '2026-11-29 10:00:00 UTC' });
            await settle();
            const pre = find(v, e => e.attrs['data-part'] === 'log-text')[0];
            const more = action(v, 'log-more');
            const first = { text: text(pre), moreHidden: more.hidden, mono: pre.set.has('logview-text') };
            more.listeners.click();
            await settle();
            const afterMore = { text: text(pre), moreHidden: more.hidden, last: calls[calls.length - 1] };
            const wrap = action(v, 'log-wrap');
            const wrapBefore = { pressed: wrap.attrs['aria-pressed'], nowrap: pre.set.has('nowrap') };
            wrap.listeners.click();
            const wrapOff = { pressed: wrap.attrs['aria-pressed'], nowrap: pre.set.has('nowrap') };
            wrap.listeners.click();
            const wrapOn = { pressed: wrap.attrs['aria-pressed'], nowrap: pre.set.has('nowrap') };
            action(v, 'log-copy').listeners.click();
            action(v, 'log-copy-all').listeners.click();
            action(v, 'log-download').listeners.click();
            await settle();
            console.log(JSON.stringify({ first, afterMore, wrapBefore, wrapOff, wrapOn, copied, download: globalThis.__clicked.download, label: v.attrs['aria-label'] }));
            """);
        if (r is not { } v) return;
        var first = v.GetProperty("first");
        Assert.Equal("LATE\n", first.GetProperty("text").GetString());
        Assert.False(first.GetProperty("moreHidden").GetBoolean()); // the chunk starts after byte 0, so "Load earlier" shows
        Assert.True(first.GetProperty("mono").GetBoolean());
        var more = v.GetProperty("afterMore");
        Assert.Equal("EARLIER\nLATE\n", more.GetProperty("text").GetString());
        Assert.True(more.GetProperty("moreHidden").GetBoolean());
        Assert.EndsWith("before=100", more.GetProperty("last").GetString(), StringComparison.Ordinal);
        Assert.Equal("true", v.GetProperty("wrapBefore").GetProperty("pressed").GetString());
        Assert.False(v.GetProperty("wrapBefore").GetProperty("nowrap").GetBoolean());
        Assert.Equal("false", v.GetProperty("wrapOff").GetProperty("pressed").GetString());
        Assert.True(v.GetProperty("wrapOff").GetProperty("nowrap").GetBoolean());
        Assert.False(v.GetProperty("wrapOn").GetProperty("nowrap").GetBoolean());
        var copied = v.GetProperty("copied").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal("EARLIER\nLATE\n", copied[0]);
        Assert.Equal("Step: implementer round 1\nTask: 7\nTime: 2026-11-29 10:00:00 UTC\n\nEARLIER\nLATE\n", copied[1]);
        Assert.Equal("claude-stderr.txt", v.GetProperty("download").GetString());
    }

    [Fact]
    public void A_failed_step_shows_Open_log_as_a_prominent_button_next_to_its_reason()
    {
        var r = Eval("""
            const { logBlock } = await import('./pipeline.js');
            const block = logBlock([{ stage: 'Build', lines: [
              { time: 'a', actor: 'implementer round 1', state: 'done', message: 'ok', logDir: 'runs/7/1-implementer' },
              { time: 'b', actor: 'implementer round 2', state: 'failed', message: 'build failed', problem: true, logDir: 'runs/7/2-implementer' } ] }],
              { key: 'demo', taskId: '7' });
            const rows = find(block, e => has(e, 'log-line'));
            const link = row => find(row, e => e.attrs['data-action'] === 'open-log')[0];
            const inReason = find(rows[1], e => has(e, 'lm')).map(m => find(m, e => e.attrs['data-action'] === 'open-log').length);
            console.log(JSON.stringify({ ok: link(rows[0]).attrs.class, failed: link(rows[1]).attrs.class, inReason }));
            """);
        if (r is not { } v) return;
        Assert.DoesNotContain("prominent", v.GetProperty("ok").GetString(), StringComparison.Ordinal);
        Assert.Contains("prominent", v.GetProperty("failed").GetString(), StringComparison.Ordinal);
        // #854: the .bt family, red outline for a failed step, a quiet text button for the others.
        Assert.Contains("bt dz", v.GetProperty("failed").GetString(), StringComparison.Ordinal);
        Assert.Contains("bt g", v.GetProperty("ok").GetString(), StringComparison.Ordinal);
        Assert.Equal([1], v.GetProperty("inReason").EnumerateArray().Select(x => x.GetInt32()));
    }

    [Fact]
    public void A_task_with_no_step_shows_the_empty_state_and_a_task_with_steps_does_not()
    {
        var r = Eval("""
            const { pipelineEmpty, detailPanel } = await import('./pipeline.js');
            const item = { id: '7', title: 't' };
            const none = { log: [], cost: { rows: [] }, live: false };
            const line = pipelineEmpty(item, none, []);
            const withLog = pipelineEmpty(item, { ...none, log: [{ stage: 'Triage', lines: [{ actor: 'triage' }] }] }, []);
            const withRun = pipelineEmpty({ ...item, lastRun: { id: 1 } }, none, []);
            const withJob = pipelineEmpty(item, none, [{ job: { id: 'j', workItemId: '7' } }]);
            const withCost = pipelineEmpty(item, { ...none, cost: { rows: [{}] } }, []);
            const panel = detailPanel('demo', item, { dots: [], stages: [], outsideAutopilot: false }, { tab: 'progress' }, () => {}, [], () => {}, none, null, { hash: null });
            console.log(JSON.stringify({ line: text(line), withLog: withLog === null, withRun: withRun === null, withJob: withJob === null, withCost: withCost === null,
              inPanel: find(panel, e => e.attrs['data-part'] === 'pipeline-empty').map(text) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("No run yet. Triage this task or add it to the pool to start one.", v.GetProperty("line").GetString());
        Assert.True(v.GetProperty("withLog").GetBoolean());
        Assert.True(v.GetProperty("withRun").GetBoolean());
        Assert.True(v.GetProperty("withJob").GetBoolean());
        Assert.True(v.GetProperty("withCost").GetBoolean());
        Assert.Equal(["No run yet. Triage this task or add it to the pool to start one."], v.GetProperty("inPanel").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_background_job_with_output_has_an_Open_log_link_and_one_without_has_none()
    {
        var r = Eval("""
            const { jobSection } = await import('./pipeline.js');
            const links = s => find(s, e => e.attrs['data-action'] === 'open-log');
            const withLog = jobSection('demo', { job: { id: 'j1', workItemId: '7', isActive: false, status: 'succeeded' }, logTail: 'x' }, () => {});
            const failed = jobSection('demo', { job: { id: 'j2', workItemId: '7', isActive: false, status: 'failed' }, logTail: 'x' }, () => {});
            const empty = jobSection('demo', { job: { id: 'j3', workItemId: '7', isActive: true, status: 'queued', createdAt: new Date().toISOString() }, logTail: '' }, () => {});
            console.log(JSON.stringify({ withLog: links(withLog).length, failed: links(failed).map(l => l.attrs.class), empty: links(empty).length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("withLog").GetInt32());
        Assert.Contains("prominent", Assert.Single(v.GetProperty("failed").EnumerateArray()).GetString(), StringComparison.Ordinal);
        Assert.Equal(0, v.GetProperty("empty").GetInt32());
    }

    [Fact]
    public void The_viewer_switches_between_the_files_of_a_step_and_hides_the_switch_for_one_file()
    {
        var r = Eval("""
            const calls = [];
            globalThis.__get = async u => {
              calls.push(u);
              if (u.includes('/logs/files')) return u.includes('one') ? { defaultPath: 'one/log.txt', files: [{ path: 'one/log.txt', name: 'log.txt' }] }
                : { defaultPath: 'runs/7/1-implementer/claude-stderr.txt', files: [
                  { path: 'runs/7/1-implementer/claude-stderr.txt', name: 'claude-stderr.txt' }, { path: 'runs/7/1-implementer/claude-stdout.json', name: 'claude-stdout.json' }] };
              return { text: u.includes('stdout') ? 'RESULT' : 'ERR', start: 0, name: 'x' };
            };
            const { logViewer } = await import('./logviewer.js');
            const v = logViewer({ key: 'demo', taskId: '7', dir: 'runs/7/1-implementer', title: 't' });
            await settle();
            const pre = find(v, e => e.attrs['data-part'] === 'log-text')[0];
            const buttons = find(v, e => e.attrs['data-action'] === 'log-file');
            const before = text(pre);
            buttons[1].listeners.click();
            await settle();
            const single = logViewer({ key: 'demo', taskId: '7', dir: 'one', title: 't' });
            await settle();
            console.log(JSON.stringify({ names: buttons.map(text), before, after: text(pre), pressed: buttons.map(b => b.attrs['aria-pressed']),
              single: find(single, e => e.attrs['data-action'] === 'log-file').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["claude-stderr.txt", "claude-stdout.json"], v.GetProperty("names").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("ERR", v.GetProperty("before").GetString());
        Assert.Equal("RESULT", v.GetProperty("after").GetString());
        Assert.Equal(["false", "true"], v.GetProperty("pressed").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("single").GetInt32());
    }

    private static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, @"(^|\n)" + Regex.Escape(selector) + @" \{([^}]*)\}");
        Assert.True(m.Success, "rule " + selector + " missing");
        return m.Groups[2].Value;
    }

    [Fact]
    public void The_viewer_css_uses_the_ui_tokens_so_it_follows_light_and_dark_and_fits_a_phone()
    {
        var css = WwwrootFiles.Read("app.css");

        var text = Rule(css, ".logview-text");
        Assert.Contains("var(--log)", text, StringComparison.Ordinal);
        Assert.Contains("var(--text)", text, StringComparison.Ordinal);
        Assert.Contains("var(--mono)", text, StringComparison.Ordinal);
        Assert.Contains("pre-wrap", text, StringComparison.Ordinal);
        Assert.Contains("overflow-wrap: anywhere", text, StringComparison.Ordinal); // a long line never scrolls the phone sideways
        Assert.Contains("white-space: pre;", Rule(css, ".logview-text.nowrap"), StringComparison.Ordinal);
        var box = Rule(css, ".logview");
        Assert.Contains("var(--line)", box, StringComparison.Ordinal);
        Assert.Contains("var(--surface)", box, StringComparison.Ordinal);
        Assert.Contains("var(--red)", Rule(css, ".slog .log-line .open-log.prominent"), StringComparison.Ordinal);
        Assert.Contains("flex-wrap: wrap", Rule(css, ".logview-bar"), StringComparison.Ordinal);
        Assert.Matches(@"@media \(max-width: 640px\) \{ \.logview-bar button \{ min-height: 44px; \} \}", css);

        // Only tokens: the viewer block holds no colour literal, and the tokens it uses exist in light and in both dark blocks.
        var from = css.IndexOf("/* Open log link and in-page viewer", StringComparison.Ordinal);
        var block = css[from..css.IndexOf("@media (max-width: 760px)", from, StringComparison.Ordinal)];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", block);
        foreach (var token in new[] { "--log", "--line", "--line-soft", "--surface", "--text", "--muted", "--link", "--red" })
        {
            // Light, the prefers-color-scheme block and the data-theme block.
            Assert.True(Regex.Matches(css, "(?<![\\w-])" + Regex.Escape(token) + @"\s*:").Count >= 3, token + " is not defined for light and both dark blocks");
        }
    }
}
