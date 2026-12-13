using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Task 567: the task's open question is answered in the Pipeline detail panel with the Inbox question card.</summary>
public sealed class PipelineQuestionTests
{
    private const string Api = """
        export const calls = [];
        const question = { id: '7', title: 'Seven', question: 'Which way?', stale: false, canAnswer: true, options: ['Left', 'Right'], recommended: 1, inPool: false };
        const tracker = { id: '8', title: 'Eight', question: 'Which tool?', stale: false, canAnswer: false, trackerUrl: 'https://tracker.example/8', options: ['Alpha', 'Beta', 'Gamma'], recommended: 1, inPool: false };
        let answered = false;
        export const get = async url => {
          calls.push({ method: 'GET', url });
          if (url.endsWith('/needs-human')) return answered ? [] : [question, tracker];
          return {};
        };
        export const post = async (url, body) => {
          calls.push({ method: 'POST', url, body });
          answered = true;
          return { triageJob: null, note: mock.note };
        };
        export const mock = { note: null };
        export const put = async () => ({});
        """;

    private static JsonElement? Run(string body)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-question-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), Api);
            foreach (var name in Directory.GetFiles(Path.GetDirectoryName(WwwrootFiles.FullPath("js/pipeline.js"))!, "*.js"))
            {
                if (Path.GetFileName(name) != "api.js") File.Copy(name, Path.Combine(work, Path.GetFileName(name)));
            }

            File.WriteAllText(Path.Combine(work, "check.mjs"), PipelineRunStepsTests.FakeDom + "globalThis.setTimeout = (f) => 0;\n" + body);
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
    public void A_needs_human_task_shows_the_question_card_in_the_panel_and_only_Save_saves()
    {
        var r = Run("""
            const { detailPanel, needsAnswer, questionBlock } = await import('./pipeline.js');
            const api = await import('./api.js');
            const item = { id: 7, title: 'Seven', triage: { label: 'needs-human' } };
            const card = { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [{ step: 'Triage', id: 'triage', state: 'problem' }], outsideAutopilot: false };
            let changed = 0;
            const q = await questionBlock('k', item, () => { changed++; });
            const panel = detailPanel('k', item, card, { tab: 'progress' }, () => {}, [], async () => {}, null, q.element);
            const inPanel = find(panel, e => e.attrs['data-part'] === 'question').length;
            const question = find(panel, e => has(e, 'question')).map(text);
            const options = find(panel, e => e.attrs['data-option']);
            await options.find(o => o.attrs['data-option'] === 'A').listeners.click();
            const postsAfterPick = api.calls.filter(c => c.method === 'POST').length;
            const picked = find(panel, e => e.attrs['data-option'] === 'A')[0].attrs['aria-pressed'];
            const save = find(panel, e => e.tag === 'button' && /^Save/.test(text(e)))[0];
            await save.listeners.click();
            await new Promise(r => setImmediate(r));
            const posts = api.calls.filter(c => c.method === 'POST');
            q.stop();
            console.log(JSON.stringify({
              inPanel, question, postsAfterPick, picked, posts, changed,
              needs: [needsAnswer(item, card), needsAnswer({ id: 8, triage: { label: 'agent-ready' } }, { dots: [{ step: 'Triage', id: 'triage', state: 'done' }] }), needsAnswer({ id: 9 }, { dots: [{ step: 'Triage', id: 'triage', state: 'problem' }] })],
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("inPanel").GetInt32());
        Assert.Equal(["Which way?"], v.GetProperty("question").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("postsAfterPick").GetInt32());
        Assert.Equal("true", v.GetProperty("picked").GetString());
        var post = Assert.Single(v.GetProperty("posts").EnumerateArray());
        Assert.Equal("/projects/k/tasks/7/answer-and-continue", post.GetProperty("url").GetString());
        Assert.Equal("Option A: Left", post.GetProperty("body").GetProperty("text").GetString());
        Assert.True(v.GetProperty("changed").GetInt32() >= 1);
        Assert.Equal([true, false, true], v.GetProperty("needs").EnumerateArray().Select(x => x.GetBoolean()));
    }

    [Fact]
    public void A_tracker_question_shows_its_options_numbered_and_read_only_with_no_buttons_and_the_bar_names_the_tracker()
    {
        var r = Run("""
            const { questionBlock } = await import('./pipeline.js');
            const { nextStep } = await import('./nextbar.js');
            const item = { id: 8, title: 'Eight', triage: { label: 'needs-human' } };
            const q = await questionBlock('k', item, () => {});
            const items = find(q.element, e => e.tag === 'li').map(text);
            q.element.querySelector = () => find(q.element, e => e.attrs['data-part'] === 'tracker-note')[0] || null; // the fake DOM has no selectors
            const bar = nextStep({ key: 'k', item, card: { dots: [{ step: 'Triage', id: 'triage', state: 'problem' }], stages: [], detail: { meta: [], result: '-', note: '-' } }, jobs: [], question: q.element });
            const out = {
              items,
              recommended: find(q.element, e => has(e, 'badge') && text(e) === 'Recommended').length,
              buttons: find(q.element, e => e.tag === 'button' || e.attrs['data-option']).length,
              note: find(q.element, e => e.attrs['data-part'] === 'tracker-note').map(text),
              link: find(q.element, e => e.tag === 'a').map(e => e.attrs.href),
              bar: text(bar),
            };
            q.stop();
            console.log(JSON.stringify(out));
            """);
        if (r is not { } v) return;
        Assert.Equal(["1Alpha", "2BetaRecommended", "3Gamma"], v.GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("recommended").GetInt32());
        Assert.Equal(0, v.GetProperty("buttons").GetInt32());
        Assert.Equal(["This task lives in the tracker. Answer in a comment there."], v.GetProperty("note").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["https://tracker.example/8"], v.GetProperty("link").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Answer in a comment in the tracker. Triage reads it there on its next run.", v.GetProperty("bar").GetString());
    }

    [Fact]
    public void Save_and_continue_while_the_same_task_is_already_triaging_sends_no_second_triage_and_no_red_toast()
    {
        var r = Run("""
            const { questionBlock } = await import('./pipeline.js');
            const api = await import('./api.js');
            api.mock.note = 'Triage of #7 is already running (process 42); its result shows here when it ends.';
            const q = await questionBlock('k', { id: 7, title: 'Seven', triage: { label: 'needs-human' } }, () => {});
            await find(q.element, e => e.attrs['data-option'] === 'A')[0].listeners.click();
            const save = find(q.element, e => e.tag === 'button' && /^Save/.test(text(e)))[0];
            await save.listeners.click();
            await new Promise(r => setImmediate(r));
            const shown = find(document.getElementById('toasts'), e => has(e, 'toast'));
            q.stop();
            console.log(JSON.stringify({
              triagePosts: api.calls.filter(c => c.method === 'POST' && c.url.endsWith('/triage')).length,
              bad: shown.filter(e => has(e, 'bad')).length,
              count: shown.length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("triagePosts").GetInt32());
        Assert.Equal(0, v.GetProperty("bad").GetInt32());
        Assert.True(v.GetProperty("count").GetInt32() >= 2);
    }

    [Fact]
    public void A_task_whose_question_is_not_open_shows_no_empty_card()
    {
        var r = Run("""
            const { questionBlock } = await import('./pipeline.js');
            const q = await questionBlock('k', { id: 99, title: 'Other', triage: { label: 'needs-human' } }, () => {});
            console.log(JSON.stringify({ text: text(q.element), parts: find(q.element, e => has(e, 'card')).length }));
            q.stop();
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("parts").GetInt32());
        Assert.DoesNotContain("Nothing waits", v.GetProperty("text").GetString(), StringComparison.Ordinal);
    }
}
