using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>A task taken in from a GitHub issue stays editable and links to its issue (task 625). Pure functions, run in Node.</summary>
public sealed class IntakeTaskLinkTests
{
    private static JsonElement? Run(string body)
    {
        var file = new Uri(WwwrootFiles.FullPath("js/taskedit-lock.js")).AbsoluteUri;
        var script = $"const L = await import('{file}');\n{body}";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    [Fact]
    public void A_github_task_is_editable_and_has_an_issue_link()
    {
        var r = Run("console.log(JSON.stringify(L.trackerProps({ task: { externalId: 'github:acme/widgets#41', externalUrl: 'https://github.com/acme/widgets/issues/41' } })));");
        if (r is not { } result) { return; }
        Assert.False(result.GetProperty("readOnly").GetBoolean());
        Assert.Equal("GitHub #41", result.GetProperty("issue").GetProperty("text").GetString());
        Assert.Equal("https://github.com/acme/widgets/issues/41", result.GetProperty("issue").GetProperty("url").GetString());
    }

    [Fact]
    public void A_link_that_is_not_https_github_is_not_shown()
    {
        var r = Run("console.log(JSON.stringify([L.githubIssue({ externalId: 'github:a/b#1', externalUrl: 'javascript:alert(1)' }), L.githubIssue({ externalId: 'github:a/b#1', externalUrl: 'https://evil.example/a' }), L.githubIssue({ externalId: 'ado:5', externalUrl: 'https://github.com/a/b/issues/5' })]));");
        if (r is not { } result) { return; }
        Assert.All(result.EnumerateArray(), e => Assert.Equal(JsonValueKind.Null, e.ValueKind));
    }

    [Fact]
    public void Other_tracker_tasks_stay_read_only()
    {
        var r = Run("console.log(JSON.stringify(L.trackerProps({ task: { externalId: 'ado:5', externalUrl: 'https://dev.azure.com/x' } })));");
        if (r is not { } result) { return; }
        Assert.True(result.GetProperty("readOnly").GetBoolean());
    }
}
