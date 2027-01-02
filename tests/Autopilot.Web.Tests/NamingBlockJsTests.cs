using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The Naming block of the review page runs in Node with a tiny fake DOM (skipped when Node is missing): markers,
/// the refresh on load for a restored draft, the live update after an edit and the validity that blocks Create.
/// </summary>
public sealed class NamingBlockJsTests
{
    private const string FakeApi = """
        export const get = async () => ({});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.kids = []; this.value = ''; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.cls = String(v); }
          get className() { return this.cls || ''; }
          append(...k) { this.kids.push(...k); }
          replaceChildren() { this.kids = []; }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        const part = (e, name) => find(e, x => x.attrs['data-part'] === name).map(text);
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }) };
        const { namingBlock, markerOf } = await import('./naming.js');
        const tick = () => new Promise(r => setTimeout(r, 0));

        const mk = (setting, label, def, detected, example) => ({ setting, label, defaultValue: def, detectedValue: detected,
          evidence: detected ? '27 of 30 subjects match' : 'No pattern found', evidenceExamples: [], warnings: [], example, problems: [] });
        const naming = { note: null, sample: { id: 42, title: 'Add retry' }, valid: true, parts: [
          mk('branchTemplate', 'Branch', 'autopilot/{id}', 'feat/{id}-{slug}', 'feat/42-add-retry'),
          mk('commitTemplate', 'Commit', '{type}: {subject}', null, 'fix: add retry'),
          mk('prTitleTemplate', 'Pull request title', '[autopilot] {title}', null, '[autopilot] Add retry') ] };

        // A fake server: the example is the template with {id} replaced, a template without {id} in a branch is invalid.
        const calls = [];
        const preview = async body => {
          calls.push(body);
          const parts = naming.parts.map(p => {
            const t = body[p.setting] || p.defaultValue;
            const problems = p.setting === 'branchTemplate' && !t.includes('{id}') ? ['The branch template needs {id}'] : [];
            return { setting: p.setting, example: t.replace('{id}', '42'), problems };
          });
          return { valid: parts.every(p => p.problems.length === 0), parts };
        };

        // 1. a draft restored with an edited template: the stale analysis must not stay on screen
        const validity = [];
        const restored = { branchTemplate: 'bug/{id}', commitTemplate: null, prTitleTemplate: null };
        const view = namingBlock(restored, naming, { onValidity: v => validity.push(v), preview });
        await tick();
        const afterLoad = { calls: calls.length, example: part(view, 'naming-example')[0], marker: part(view, 'naming-marker')[0], last: validity.at(-1) };

        // 2. editing the field updates the example live, and an invalid value blocks
        const input = find(view, e => e.attrs['data-part'] === 'naming-branchTemplate')[0];
        input.value = 'nothing';
        input.listeners.input(); await tick();
        const invalid = { example: part(view, 'naming-example')[0], problems: part(view, 'naming-problems')[0], last: validity.at(-1), draft: restored.branchTemplate };
        input.value = 'feat/{id}-x';
        input.listeners.input(); await tick();
        const fixedUp = { example: part(view, 'naming-example')[0], problems: part(view, 'naming-problems')[0], last: validity.at(-1) };

        // 3. a server that fails does not block
        const down = []; const broken = { branchTemplate: null, commitTemplate: null, prTitleTemplate: null };
        namingBlock(broken, naming, { onValidity: v => down.push(v), preview: async () => { throw new Error('offline'); } });
        await tick();

        console.log(JSON.stringify({ afterLoad, invalid, fixedUp, offlineLast: down.at(-1),
          markers: [markerOf('', 'x'), markerOf(null, 'x'), markerOf('x', 'x'), markerOf('y', 'x'), markerOf('y', null)] }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-naming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "naming.js", "dom.js" })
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
    public void A_restored_draft_is_checked_on_load_so_the_example_and_validity_match_the_field()
    {
        if (RunNode() is not { } r) return;
        var load = r.GetProperty("afterLoad");
        Assert.Equal(1, load.GetProperty("calls").GetInt32());
        Assert.Equal("bug/42", load.GetProperty("example").GetString());
        Assert.StartsWith("edited", load.GetProperty("marker").GetString());
        Assert.True(load.GetProperty("last").GetBoolean());
    }

    [Fact]
    public void Editing_updates_the_example_live_and_an_invalid_template_blocks_creating_the_project()
    {
        if (RunNode() is not { } r) return;
        var invalid = r.GetProperty("invalid");
        Assert.Equal("nothing", invalid.GetProperty("draft").GetString());
        Assert.Equal("nothing", invalid.GetProperty("example").GetString());
        Assert.Equal("The branch template needs {id}", invalid.GetProperty("problems").GetString());
        Assert.False(invalid.GetProperty("last").GetBoolean());

        var fixedUp = r.GetProperty("fixedUp");
        Assert.Equal("feat/42-x", fixedUp.GetProperty("example").GetString());
        Assert.Equal("", fixedUp.GetProperty("problems").GetString());
        Assert.True(fixedUp.GetProperty("last").GetBoolean());
        Assert.True(r.GetProperty("offlineLast").GetBoolean());
    }

    [Fact]
    public void The_marker_is_default_when_empty_detected_when_equal_and_edited_otherwise()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["default", "default", "detected", "edited", "edited"], r.GetProperty("markers").EnumerateArray().Select(x => x.GetString()!).ToArray());
    }
}
