using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Step 3 Paths names the root files and folders no writable pattern covers (task 595). Runs in Node with a tiny fake DOM.</summary>
public sealed class NotWritableLineTests
{
    private const string FakeApi = """
        export const get = async () => ({});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.kids = []; this.value = ''; this.style = {}; this.textContent = ''; this.hidden = false; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          fire(t) { (this.listeners[t] || []).forEach(f => f()); }
          set className(v) { this.cls = String(v); }
          get className() { return this.cls || ''; }
          append(...k) { this.kids.push(...k); }
        }
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: () => new FakeEl('div') };
        const { STEPS } = await import('./setupform.js');
        const paths = STEPS.find(s => s.id === 3);
        const line = (writable, rootEntries) => {
          const draft = { writablePaths: writable, riskPaths: [], testPaths: [], context: [] };
          const view = paths.build(draft, { mode: 'new', analysis: { context: [], rootEntries } });
          const el = find(view, e => e.attrs['data-part'] === 'not-writable')[0];
          return { el, area: find(view, e => e.tag === 'textarea')[0], draft };
        };
        const root = ['README.md', 'CONTRIBUTING.md', 'Autopilot.slnx', 'src/', 'tests/', 'docs/'];
        const missing = line(['src/**', 'tests/**'], root);
        const covered = line(['*.md', '*.slnx', 'src/**', 'tests/**', 'docs/**'], root);
        const edit = line(['src/**'], ['README.md', 'src/']);
        edit.area.value = 'src/**\n*.md';
        edit.area.fire('input');
        const none = paths.build({ writablePaths: [], riskPaths: [], testPaths: [], context: [] }, { mode: 'new' });
        console.log(JSON.stringify({
          missing: { text: missing.el.textContent, hidden: missing.el.hidden },
          covered: { text: covered.el.textContent, hidden: covered.el.hidden },
          edited: { text: edit.el.textContent, hidden: edit.el.hidden, patterns: edit.draft.writablePaths },
          noAnalysisHidden: find(none, e => e.attrs['data-part'] === 'not-writable')[0].hidden,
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-notwritable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "setupform.js", "contextpicker.js", "pipelinechoice.js", "dom.js", "pathcover.js" })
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
    public void Paths_step_names_root_files_that_no_writable_pattern_covers()
    {
        if (RunNode() is not { } r) return;
        var missing = r.GetProperty("missing");
        Assert.False(missing.GetProperty("hidden").GetBoolean());
        var text = missing.GetProperty("text").GetString()!;
        Assert.StartsWith("Not writable: README.md, CONTRIBUTING.md, Autopilot.slnx, docs/.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Paths_step_shows_no_line_when_every_root_entry_is_covered_and_follows_edits()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("covered").GetProperty("hidden").GetBoolean());
        Assert.Equal("", r.GetProperty("covered").GetProperty("text").GetString());
        Assert.True(r.GetProperty("edited").GetProperty("hidden").GetBoolean());
        Assert.Equal(["src/**", "*.md"], r.GetProperty("edited").GetProperty("patterns").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(r.GetProperty("noAnalysisHidden").GetBoolean());
    }
}
