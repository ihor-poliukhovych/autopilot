using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The setup form's texts follow what was found: the build and test hints use the detected stack, and the base
/// branch fix matches the warning or failure it belongs to. The form runs in Node with a tiny fake DOM (skipped when Node is missing).
/// </summary>
public sealed class SetupHintTests
{
    [Fact]
    public void A_remote_only_base_branch_warning_gets_a_hint_about_the_remote_copy_not_about_a_missing_branch()
    {
        var line = new CheckLine(CheckLine.Warn, "base branch", "main exists only as origin/main; that copy is used", "git branch main origin/main");

        var fix = SetupService.PlainFix(line)!;

        Assert.Contains("remote copy", fix, StringComparison.Ordinal);
        Assert.Contains("git branch main origin/main", fix, StringComparison.Ordinal);
        Assert.DoesNotContain("Use the name of a branch that exists", fix, StringComparison.Ordinal);
        Assert.DoesNotContain("git fetch", fix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_base_branch_still_gets_the_use_an_existing_branch_hint()
    {
        var line = new CheckLine(CheckLine.Fail, "base branch", "branch \"dev\" does not exist, locally or as a remote-tracking branch",
            "Create it and commit to it, run 'git fetch' if it is on the server, or set baseBranch in .autopilot/autopilot.json.");

        var fix = SetupService.PlainFix(line)!;

        Assert.Contains("Use the name of a branch that exists", fix, StringComparison.Ordinal);
        Assert.Contains("run 'git fetch'", fix, StringComparison.Ordinal);
        Assert.DoesNotContain("autopilot.json", fix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_module_failure_says_the_dependencies_are_not_installed_in_this_interpreter()
    {
        var line = new CheckLine(CheckLine.Fail, "test command", "python -m pytest failed\n  | /usr/bin/python: No module named pytest",
            "Make the tests pass on the base branch, or change the test command in .autopilot/autopilot.json.");

        var fix = SetupService.PlainFix(line)!;

        Assert.Contains("not installed in this interpreter", fix, StringComparison.Ordinal);
        Assert.Contains("No module named pytest", fix, StringComparison.Ordinal);
        Assert.Contains("virtual environment", fix, StringComparison.Ordinal);
        Assert.Contains("install step", fix, StringComparison.Ordinal);
        Assert.DoesNotContain("Make the tests pass on the base branch", fix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_different_python_failure_names_the_needed_and_the_found_version()
    {
        var line = new CheckLine(CheckLine.Fail, "build command",
            "pip failed\n  | ERROR: Package 'maintplan' requires a different Python: 3.12.10 not in '<3.15,>=3.14'",
            "Fix commands.build.");

        var fix = SetupService.PlainFix(line)!;

        Assert.Contains("3.12.10", fix, StringComparison.Ordinal);
        Assert.Contains("<3.15,>=3.14", fix, StringComparison.Ordinal);
        Assert.Contains("different Python", fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_step_check_shows_the_remote_copy_hint_for_a_base_branch_warning()
    {
        await using var ui = new UiFixture();
        ui.Checker.Lines = r =>
        [
            new CheckLine(CheckLine.Ok, "git repository", r.RepositoryFolder),
            new CheckLine(CheckLine.Warn, "base branch", "main exists only as origin/main; that copy is used", "git branch main origin/main"),
        ];

        var (status, body) = await ui.PostAsync("/api/wizard/check", new { step = 1, draft = ui.Draft() });

        Assert.Equal(HttpStatusCode.OK, status);
        var branch = body.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "base branch");
        var fix = branch.GetProperty("fix").GetString()!;
        Assert.Contains("remote copy", fix, StringComparison.Ordinal);
        Assert.DoesNotContain("Use the name of a branch that exists", fix, StringComparison.Ordinal);
    }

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
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: () => new FakeEl('div') };
        const { STEPS } = await import('./setupform.js');
        const commands = STEPS.find(s => s.id === 2);
        const shown = ctx => text(commands.build({ buildCommand: '', testCommand: '' }, ctx));
        const stack = kind => ({ stacks: [{ kind, path: '.', evidence: 'x' }] });
        console.log(JSON.stringify({
          node: shown({ mode: 'new', analysis: stack('node') }),
          dotnet: shown({ mode: 'new', analysis: stack('dotnet') }),
          settings: shown({ mode: 'edit', projectKey: 'demo' }),
          unknown: shown({ mode: 'new', analysis: { stacks: [] } }),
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-setuphints-" + Guid.NewGuid().ToString("N"));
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
    public void A_node_stack_gets_npm_examples_and_no_dotnet()
    {
        if (RunNode() is not { } r) return;
        var shown = r.GetProperty("node").GetString()!;
        Assert.Contains("npm run build", shown, StringComparison.Ordinal);
        Assert.Contains("npm test", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dotnet_stack_still_gets_dotnet_examples()
    {
        if (RunNode() is not { } r) return;
        var shown = r.GetProperty("dotnet").GetString()!;
        Assert.Contains("dotnet build", shown, StringComparison.Ordinal);
        Assert.Contains("dotnet test", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("npm", shown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("unknown")]
    public void Without_a_known_stack_the_hints_name_no_tool(string which)
    {
        if (RunNode() is not { } r) return;
        var shown = r.GetProperty(which).GetString()!;
        Assert.Contains("builds the project", shown, StringComparison.Ordinal);
        Assert.Contains("runs the tests", shown, StringComparison.Ordinal);
        foreach (var tool in new[] { "dotnet", "npm", "pytest", "cargo", "go test", "mvn", "gradle" })
            Assert.DoesNotContain(tool, shown, StringComparison.Ordinal);
    }
}
