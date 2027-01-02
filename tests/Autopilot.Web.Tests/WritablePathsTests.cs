using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 595: which named files fall outside the writable paths, and the "Not writable" line of the Paths step.
/// Runs js/writablepaths.js in Node; without Node each test returns without asserting.
/// </summary>
public sealed class WritablePathsTests
{
    private const string Script = """
        const m = await import('./writablepaths.js');
        const w = ['src/**', 'tests/**', 'harness/**', 'integration/**'];
        console.log(JSON.stringify({
          line: m.notWritableText(w),
          covered: m.notWritableText(['*.md']),
          warning: m.outsideWarning('docs: add a short CONTRIBUTING note\nUpdate CONTRIBUTING.md and README.md', w),
          bare: m.outsideWarning('docs: add a short CONTRIBUTING note', w),
          inside: m.outsideWarning('fix src/app/main.ts and tests/a_test.py', w),
          link: m.outsideWarning('see https://example.com/guide.html and version 3.14.2', w),
          named: m.filesNamed('edit docs/guide.md, then src/x.cs.'),
          deep: m.isWritable('src/a/b/c.cs', ['src/**']),
          rootOnly: m.isWritable('src/a.cs', ['*.cs']),
        }));
        """;

    private static JsonElement? Run()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? source = null;
        while (dir is not null && source is null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "js", "writablepaths.js");
            if (File.Exists(path)) source = path;
            dir = dir.Parent;
        }

        var work = Path.Combine(Path.GetTempPath(), "autopilot-writable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.Copy(source!, Path.Combine(work, "writablepaths.js"));
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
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
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void The_paths_step_names_the_root_docs_the_writable_paths_do_not_cover()
    {
        if (Run() is not { } r) return;
        Assert.Equal("Not writable: README.md, CONTRIBUTING.md, ...", r.GetProperty("line").GetString());
        Assert.Equal(string.Empty, r.GetProperty("covered").GetString());
    }

    [Fact]
    public void A_task_text_naming_a_file_outside_the_writable_paths_gets_a_warning()
    {
        if (Run() is not { } r) return;
        var warning = r.GetProperty("warning").GetString()!;
        Assert.StartsWith("CONTRIBUTING.md, README.md are not writable in this project", warning, StringComparison.Ordinal);
        Assert.StartsWith("CONTRIBUTING.md is not writable in this project", r.GetProperty("bare").GetString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, r.GetProperty("inside").GetString());
        Assert.Equal(string.Empty, r.GetProperty("link").GetString());
        Assert.Equal(["docs/guide.md", "src/x.cs"], r.GetProperty("named").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.True(r.GetProperty("deep").GetBoolean());
        Assert.False(r.GetProperty("rootOnly").GetBoolean());
    }
}
