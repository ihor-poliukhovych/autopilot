using System.Diagnostics;
using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>
/// The mockup the Spec step drew for a task is read from git and served as a sandboxed page, so the task description
/// can show it in a frame instead of a bare path.
/// </summary>
public sealed class TaskMockupEndpointTests
{
    private const string Mockup = "<!doctype html><html><body><h1>Knowledge tree</h1></body></html>";

    [Fact]
    public async Task The_mockup_on_the_base_branch_is_served_as_a_sandboxed_page_and_a_task_without_one_is_not_found()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Directory.Delete(Path.Combine(ui.RepoFolder, ".git"), true);
        try
        {
            Directory.CreateDirectory(Path.Combine(ui.RepoFolder, "docs", "design"));
            await File.WriteAllTextAsync(Path.Combine(ui.RepoFolder, "docs", "design", "task-7-mockup.html"), Mockup);
            if (!Git(ui.RepoFolder, "init", "-q", "-b", "main") || !Git(ui.RepoFolder, "add", ".") ||
                !Git(ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init", "--no-gpg-sign")) return; // no usable git here

            using var found = await ui.Client.SendAsync(ui.Request(HttpMethod.Get, "/api/projects/demo/tasks/7/mockup"));
            using var missing = await ui.Client.SendAsync(ui.Request(HttpMethod.Get, "/api/projects/demo/tasks/8/mockup"));
            using var badId = await ui.Client.SendAsync(ui.Request(HttpMethod.Get, "/api/projects/demo/tasks/..%2F7/mockup"));

            Assert.Equal(HttpStatusCode.OK, found.StatusCode);
            Assert.Equal("text/html", found.Content.Headers.ContentType?.MediaType);
            Assert.Equal(Mockup, (await found.Content.ReadAsStringAsync()).TrimEnd());
            var csp = found.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
            Assert.Contains("sandbox", csp, StringComparison.Ordinal);
            Assert.Contains("frame-ancestors 'self'", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("script-src", csp, StringComparison.Ordinal);
            Assert.Equal("nosniff", found.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, badId.StatusCode);
        }
        finally
        {
            UnlockGitObjects(ui.RepoFolder); // git writes read-only object files; the fixture deletes the folder afterwards
        }
    }

    private static void UnlockGitObjects(string repo)
    {
        var git = Path.Combine(repo, ".git");
        if (!Directory.Exists(git)) return;
        foreach (var f in Directory.GetFiles(git, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
    }

    private static bool Git(string folder, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = Autopilot.Core.Process.GitExecutable.Start(info)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
