using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>
/// The rule documents found by the analyzer are checkboxes in the Paths step, all off, next to the warning that their
/// text is instructions from the repository. The step runs in Node with a tiny fake DOM (skipped when Node is missing).
/// </summary>
public sealed class ContextPickerTests
{
    private const string FakeApi = """
        export const get = async () => ({});
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.kids = []; this.value = ''; this.checked = false; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.cls = String(v); }
          get className() { return this.cls || ''; }
          append(...k) { this.kids.push(...k); }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: () => new FakeEl('div') };
        const { STEPS } = await import('./setupform.js');
        const paths = STEPS.find(s => s.id === 3);
        const analysis = { context: [
          { value: 'CLAUDE.md', evidence: 'project instructions (1.2 KB)', size: 1229, preview: '# Rules\nBranch names: feature/x', importedBy: null },
          { value: 'docs/agent/testing.md', evidence: 'imported by CLAUDE.md (@docs/agent/testing.md)', size: 300, preview: 'Run vitest', importedBy: 'CLAUDE.md' },
        ] };
        const warning = 'Every agent run will receive the text of the files you tick here.';

        const draft = { writablePaths: [], riskPaths: [], testPaths: [], context: [] };
        const view = paths.build(draft, { mode: 'new', analysis, contextWarning: warning });
        const boxes = find(view, e => e.tag === 'input' && e.attrs.type === 'checkbox');
        const shownText = text(view);
        const area = find(view, e => e.tag === 'textarea')[3];
        const start = { boxes: boxes.map(b => b.attrs['data-path']), checked: boxes.map(b => b.checked), context: [...draft.context],
          warning: find(view, e => (e.className || '').includes('context-warning')).map(text),
          showsSize: shownText.includes('1.2 KB') && shownText.includes('300 B'), showsPreview: shownText.includes('Branch names: feature/x') };

        boxes[1].checked = true; boxes[1].listeners.change();
        boxes[0].checked = true; boxes[0].listeners.change();
        const ticked = { context: [...draft.context], area: area.value };
        boxes[1].checked = false; boxes[1].listeners.change();
        const unticked = { context: [...draft.context], area: area.value };

        const untouched = { writablePaths: [], riskPaths: [], testPaths: [], context: [] };
        paths.build(untouched, { mode: 'new', analysis, contextWarning: warning });
        const none = paths.build({ writablePaths: [], riskPaths: [], testPaths: [], context: [] }, { mode: 'new' });

        console.log(JSON.stringify({ start, ticked, unticked, untouched: untouched.context,
          noAnalysisBoxes: find(none, e => e.tag === 'input' && e.attrs.type === 'checkbox').length }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-contextpicker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "setupform.js", "contextpicker.js", "pipelinechoice.js", "dom.js", "writablepaths.js", "adoquery.js" })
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

    private static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public void Each_rules_document_is_an_unticked_checkbox_with_its_size_and_preview_next_to_the_warning()
    {
        if (RunNode() is not { } r) return;
        var start = r.GetProperty("start");
        Assert.Equal(["CLAUDE.md", "docs/agent/testing.md"], Strings(start.GetProperty("boxes")));
        Assert.All(start.GetProperty("checked").EnumerateArray(), c => Assert.False(c.GetBoolean()));
        Assert.Empty(start.GetProperty("context").EnumerateArray());
        Assert.Equal(["Every agent run will receive the text of the files you tick here."], Strings(start.GetProperty("warning")));
        Assert.True(start.GetProperty("showsSize").GetBoolean());
        Assert.True(start.GetProperty("showsPreview").GetBoolean());
        Assert.Equal(0, r.GetProperty("noAnalysisBoxes").GetInt32());
    }

    [Fact]
    public void Ticking_adds_the_path_to_the_context_documents_list_and_unticking_removes_it()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["docs/agent/testing.md", "CLAUDE.md"], Strings(r.GetProperty("ticked").GetProperty("context")));
        Assert.Equal("docs/agent/testing.md\nCLAUDE.md", r.GetProperty("ticked").GetProperty("area").GetString());
        Assert.Equal(["CLAUDE.md"], Strings(r.GetProperty("unticked").GetProperty("context")));
        Assert.Equal("CLAUDE.md", r.GetProperty("unticked").GetProperty("area").GetString());
        Assert.Empty(r.GetProperty("untouched").EnumerateArray());
    }

    [Fact]
    public void The_warning_names_the_risk_of_repository_instructions()
    {
        Assert.Contains(RepoAssets.PromptInjectionWarning, AnalyzeResult.RepositoryInstructionsWarning, StringComparison.Ordinal);
        Assert.Contains("every agent run", AnalyzeResult.RepositoryInstructionsWarning, StringComparison.OrdinalIgnoreCase);
    }

    private static string FolderWith(string name, params (string Path, string Content)[] files)
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-analyze-" + Guid.NewGuid().ToString("N")[..10], name);
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return folder;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_saved_context_list_is_empty_unless_a_document_was_ticked(bool tick)
    {
        await using var ui = new UiFixture();
        var key = tick ? "ticked" : "unticked";
        var folder = FolderWith(key, ("Shop.sln", ""), ("src/Api/Api.csproj", "<Project/>"), ("CLAUDE.md", "rules"));
        var (_, analyzed) = await ui.PostAsync("/api/wizard/analyze", new { folder });
        var draft = JsonNode.Parse(analyzed.GetProperty("draft").GetRawText())!;
        Assert.Empty(draft["context"]!.AsArray());
        if (tick)
        {
            draft["context"] = new JsonArray("CLAUDE.md"); // what ticking the CLAUDE.md box puts in the draft
        }

        var (created, body) = await ui.PostAsync("/api/projects", draft);

        Assert.True(created == HttpStatusCode.Created, body.ToString());
        var config = ConfigLoader.Load(folder, ui.Workspace.ProjectFolder(draft["key"]!.GetValue<string>()));
        Assert.Equal(tick ? ["CLAUDE.md"] : [], config.Context);
    }
}
