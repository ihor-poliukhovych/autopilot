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

    [Fact]
    public async Task A_repository_file_is_served_from_git_only_when_the_task_links_to_it_and_every_other_path_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Directory.Delete(Path.Combine(ui.RepoFolder, ".git"), true);
        try
        {
            var folder = Path.Combine(ui.RepoFolder, "docs", "mockups");
            Directory.CreateDirectory(folder);
            var picture = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3 };
            await File.WriteAllTextAsync(Path.Combine(folder, "a.html"), Mockup);
            await File.WriteAllTextAsync(Path.Combine(folder, "unlinked.html"), Mockup);
            await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "text");
            await File.WriteAllBytesAsync(Path.Combine(folder, "p.png"), picture);
            await File.WriteAllBytesAsync(Path.Combine(folder, "big.png"), new byte[Autopilot.Core.Tasks.TaskAttachments.MaxBytes + 1]);
            var linked = false;
            try
            {
                File.CreateSymbolicLink(Path.Combine(folder, "link.html"), "a.html");
                linked = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // no symbolic links on this machine: that case is not checked here
            }

            if (!Git(ui.RepoFolder, "init", "-q", "-b", "main") || !Git(ui.RepoFolder, "add", ".") ||
                !Git(ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init", "--no-gpg-sign")) return; // no usable git here

            await File.WriteAllTextAsync(Path.Combine(folder, "a.html"), "<p>changed in the working folder</p>");
            await File.WriteAllTextAsync(Path.Combine(folder, "wt.html"), Mockup); // never committed
            var links = new[]
            {
                "docs/mockups/a.html", "docs/mockups/p.png", "docs/mockups/big.png", "docs/mockups/notes.txt", "docs/mockups/link.html",
                "docs/mockups/gone.html", "docs/mockups/wt.html", "/docs/mockups/a.html", "docs/../docs/mockups/a.html", "docs/mockups/../a.html",
                "docs/.git/a.html", "docs/.GIT/a.html", "docs//mockups/a.html", "docs\\mockups\\a.html", "C:/x/a.html",
            };
            var task = new Autopilot.Core.Tasks.LocalTaskService(ui.Workspace, "demo").Add("Show it", string.Join("\n", links.Select(l => $"[file]({l})")));
            async Task<HttpResponseMessage> Get(string path, int id = 0) =>
                await ui.Client.SendAsync(ui.Request(HttpMethod.Get, $"/api/projects/demo/tasks/{(id == 0 ? task.Number : id)}/repo-file?path={Uri.EscapeDataString(path)}"));

            using var page = await Get("docs/mockups/a.html");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
            Assert.Equal(Mockup, (await page.Content.ReadAsStringAsync()).TrimEnd()); // the committed file, not the working folder's
            Assert.Equal(Autopilot.Web.TaskMockups.Policy, page.Headers.GetValues("Content-Security-Policy").Single());
            Assert.DoesNotContain("script-src", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
            Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());

            using var image = await Get("docs/mockups/p.png");
            Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
            Assert.Equal(picture, await image.Content.ReadAsByteArrayAsync());

            using var big = await Get("docs/mockups/big.png");
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);

            var refused = links.Where(l => l is not ("docs/mockups/a.html" or "docs/mockups/p.png" or "docs/mockups/big.png")).Append("docs/mockups/unlinked.html").ToList();
            if (!linked) refused.Remove("docs/mockups/link.html");
            foreach (var path in refused)
            {
                using var answer = await Get(path);
                Assert.True(answer.StatusCode == HttpStatusCode.NotFound, $"{path} gave {answer.StatusCode}");
            }

            using var otherTask = await Get("docs/mockups/a.html", id: 9999);
            Assert.Equal(HttpStatusCode.NotFound, otherTask.StatusCode);
        }
        finally
        {
            UnlockGitObjects(ui.RepoFolder);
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
