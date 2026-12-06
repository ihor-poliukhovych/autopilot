using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real js/tasks.js in Node with a fake api (counts every call) and a tiny fake DOM (tests/Autopilot.Web.Tests/js/tasks-harness.mjs).
/// Every page module is copied, so a new import of tasks.js finds its file. Null when Node is not installed.
/// </summary>
internal static class TasksHarness
{
    private const string FakeApi = "export const get = (p) => globalThis.__api.get(p);\nexport const post = (p, b) => globalThis.__api.post(p, b);\nexport const put = (p, b) => globalThis.__api.put(p, b);\nexport const upload = (p, f) => globalThis.__api.post(p, f);\n";

    private static string Find(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine([dir.FullName, .. relative]);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(Path.Combine(relative));
    }

    // One folder per test host, read only after it is built: copying 100 modules for every test made the antivirus
    // scan each copy (D-101). Deleted when the test host ends.
    private static readonly Lazy<string> Work = new(BuildWork);

    public static JsonElement? Run(string scenario) => Run(scenario, "tasks-harness.mjs");

    /// <summary>Runs another harness script of tests/Autopilot.Web.Tests/js (for example wizard-harness.mjs) the same way.</summary>
    public static JsonElement? Run(string scenario, string harnessFile)
    {
        var work = Work.Value;
        var harness = Path.Combine(work, harnessFile);
        Assert.True(File.Exists(harness), $"No harness {harnessFile} in tests/Autopilot.Web.Tests/js.");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, work }) info.ArgumentList.Add(arg);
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

    /// <summary>The page modules with a fake api.js, the fake DOM and every harness script, in one new folder.</summary>
    private static string BuildWork()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-tasks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };

        File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
        File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(Find("src", "Autopilot.Web", "wwwroot", "js", "tasks.js"))!, "*.js"))
        {
            if (Path.GetFileName(file) != "api.js") File.Copy(file, Path.Combine(work, Path.GetFileName(file)));
        }

        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(Find("tests", "Autopilot.Web.Tests", "js", "fakedom.mjs"))!, "*.mjs"))
        {
            File.Copy(file, Path.Combine(work, Path.GetFileName(file)));
        }

        return work;
    }
}
