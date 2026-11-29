using System.Diagnostics;

namespace Autopilot.Web.Tests;

/// <summary>Checks the edit route parser (js/taskedit.js) in Node, and the shell wiring and .split CSS as text.</summary>
public sealed class TaskEditShellTests
{
    private static string Read(string rel)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", rel);
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }
        throw new FileNotFoundException(rel);
    }

    private static string? Node(string body)
    {
        var uri = new Uri(WwwrootFiles.FullPath("js/taskedit.js")).AbsoluteUri;
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add($"const m = await import('{uri}'); {body}");
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    [Theory]
    [InlineData("['368','edit']", "{\"id\":\"368\",\"edit\":true}")]
    [InlineData("[368,'edit']", "{\"id\":\"368\",\"edit\":true}")]
    [InlineData("['368']", "{\"id\":\"368\",\"edit\":false}")]
    [InlineData("['368','other']", "{\"id\":\"368\",\"edit\":false}")]
    [InlineData("[]", "{\"id\":null,\"edit\":false}")]
    [InlineData("undefined", "{\"id\":null,\"edit\":false}")]
    public void ParseEditRoute_reads_the_edit_suffix(string rest, string expected)
    {
        var r = Node($"console.log(JSON.stringify(m.parseEditRoute({rest})));");
        if (r is null) return;
        Assert.Equal(expected, r);
    }

    [Fact]
    public void Tasks_wires_the_shell_only_for_the_edit_route()
    {
        var js = Read("js/tasks.js");
        Assert.Contains("from './taskedit.js'", js);
        Assert.Contains("parseEditRoute(ctx.rest).edit", js);
        Assert.Contains("renderShell(", js);
    }

    [Fact]
    public void Shell_has_the_four_placeholder_regions_and_no_network()
    {
        var js = Read("js/taskedit.js");
        foreach (var part in new[] { "te-header", "te-text", "te-side", "te-strip" }) Assert.Contains($"'data-part': '{part}'", js);
        Assert.DoesNotContain("api.js", js);
        Assert.DoesNotContain("fetch(", js);
    }

    [Fact]
    public void Split_layout_is_340px_tree_and_stacks_below_900px()
    {
        var css = Read("app.css");
        Assert.Contains(".split { display: grid; grid-template-columns: 340px minmax(0, 1fr);", css);
        Assert.Contains("@media (max-width: 900px) {\n  .split, .tasks-layout.split { grid-template-columns: minmax(0, 1fr); }", css.Replace("\r\n", "\n"));
    }
}
