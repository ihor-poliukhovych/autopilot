using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The New task text naming a file no writable pattern covers (task 595). The helper is pure JS, run in Node.</summary>
public sealed class NonWritableNamedFilesTests
{
    private const string Script = """
        const { nonWritableNamed, nonWritableWarning, warningLine } = await import('./namedfiles.js');
        const w = ['src/**', 'tests/**'];
        class El { constructor() { this.attrs = {}; this.l = {}; this.textContent = ''; this.hidden = false; this.value = ''; }
          addEventListener(t, f) { this.l[t] = f; } }
        const h = () => new El();
        const source = new El();
        const line = warningLine(h, source, () => w);
        const start = { text: line.textContent, hidden: line.hidden };
        source.value = 'docs: add a short CONTRIBUTING note in CONTRIBUTING.md';
        source.l.input();
        const typed = { text: line.textContent, hidden: line.hidden };
        console.log(JSON.stringify({
          contributing: nonWritableNamed('docs: add a short CONTRIBUTING note in CONTRIBUTING.md', w),
          both: nonWritableNamed('Update README.md, then CONTRIBUTING.md.', w),
          inside: nonWritableNamed('Fix src/Foo/Bar.cs and tests/Foo/BarTests.cs', w),
          none: nonWritableNamed('Make the button blue, version 1.2, e.g. today', w),
          folderFile: nonWritableNamed('see docs/design/x.html', w),
          noPatterns: nonWritableNamed('README.md', []),
          bareCode: nonWritableNamed('rename Program.cs', w),
          warning: nonWritableWarning('edit README.md', w),
          emptyWarning: nonWritableWarning('edit src/a.cs', w),
          start, typed,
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-namedfiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "namedfiles.js", "pathcover.js" })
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

    private static string[] List(JsonElement r, string name) => r.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void Text_naming_a_root_file_outside_the_writable_paths_is_matched()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["CONTRIBUTING.md"], List(r, "contributing"));
        Assert.Equal(["README.md", "CONTRIBUTING.md"], List(r, "both"));
        Assert.Equal(["docs/design/x.html"], List(r, "folderFile"));
        Assert.StartsWith("Not writable: README.md.", r.GetProperty("warning").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Files_inside_writable_paths_or_no_file_name_give_no_match()
    {
        if (RunNode() is not { } r) return;
        Assert.Empty(List(r, "inside"));
        Assert.Empty(List(r, "none"));
        Assert.Empty(List(r, "noPatterns"));
        Assert.Empty(List(r, "bareCode"));
        Assert.Equal("", r.GetProperty("emptyWarning").GetString());
    }

    [Fact]
    public void Warning_line_is_hidden_until_the_text_names_a_non_writable_file()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("start").GetProperty("hidden").GetBoolean());
        Assert.False(r.GetProperty("typed").GetProperty("hidden").GetBoolean());
        Assert.Contains("CONTRIBUTING.md", r.GetProperty("typed").GetProperty("text").GetString(), StringComparison.Ordinal);
    }
}
