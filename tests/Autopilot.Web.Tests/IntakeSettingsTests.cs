using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Intake;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The "GitHub issues" block of the project settings (task 625): off by default, saved in autopilot.json, "Check now" imports into the Inbox.</summary>
public sealed class IntakeSettingsTests
{
    private const string Url = "/api/projects/demo/intake-github";

    private sealed class Reader(params GitHubIssue[] issues) : IGitHubIssueReader
    {
        public Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) => Task.FromResult<IReadOnlyList<GitHubIssue>>(issues);
    }

    private static GitHubIssue Issue(int n) => new(n, "Bug " + n, "text", ["bug"], $"https://github.com/acme/widgets/issues/{n}", "x");

    [Fact]
    public async Task The_default_view_is_off_with_the_default_labels_and_no_check()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(view.GetProperty("enabled").GetBoolean());
        Assert.Equal("bug,enhancement", string.Join(",", view.GetProperty("labels").EnumerateArray().Select(l => l.GetString())));
        Assert.Equal(30, view.GetProperty("intervalMinutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("last").ValueKind);
        Assert.Equal(0, view.GetProperty("imported").GetInt32());
        Assert.Contains("no token stored", view.GetProperty("readsWith").GetString());
    }

    [Fact]
    public async Task A_bad_repository_is_refused_and_a_good_one_is_saved()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (bad, _) = await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "not a repo" });
        Assert.NotEqual(HttpStatusCode.OK, bad);

        var (ok, view) = await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets", labels = new[] { "bug" }, intervalMinutes = 60 });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.True(view.GetProperty("enabled").GetBoolean());
        Assert.Equal("acme/widgets", view.GetProperty("repository").GetString());
        Assert.Equal(60, view.GetProperty("intervalMinutes").GetInt32());
    }

    [Fact]
    public async Task Check_now_imports_into_the_inbox_once_and_shows_the_last_check()
    {
        await using var ui = new UiFixture(issues: new Reader(Issue(41), Issue(42)));
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets" });

        var (_, first) = await ui.SendAsync(HttpMethod.Post, Url + "/check");
        var (_, second) = await ui.SendAsync(HttpMethod.Post, Url + "/check");

        Assert.Equal(2, first.GetProperty("imported").GetInt32());
        Assert.Contains("2 new issues became tasks", first.GetProperty("last").GetProperty("note").GetString());
        Assert.Contains("No new issues", second.GetProperty("last").GetProperty("note").GetString());
        Assert.Equal(2, second.GetProperty("imported").GetInt32());
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        Assert.Equal(2, tasks.List(includeClosed: true).Count);
        Assert.Equal("https://github.com/acme/widgets/issues/41", tasks.FindByExternalId("github:acme/widgets#41")!.ExternalUrl);
    }

    [Fact]
    public async Task Close_on_merge_is_saved_alone_and_leaves_the_other_settings()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (_, before) = await ui.GetAsync(Url);
        Assert.False(before.GetProperty("closeOnMerge").GetBoolean());
        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets", labels = new[] { "bug" }, intervalMinutes = 60 });

        foreach (var value in new[] { true, false })
        {
            var (status, saved) = await ui.SendAsync(HttpMethod.Put, Url, new { closeOnMerge = value });
            var (_, reloaded) = await ui.GetAsync(Url);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(value, saved.GetProperty("closeOnMerge").GetBoolean());
            Assert.Equal(value, reloaded.GetProperty("closeOnMerge").GetBoolean());
            Assert.True(reloaded.GetProperty("enabled").GetBoolean());
            Assert.Equal("acme/widgets", reloaded.GetProperty("repository").GetString());
            Assert.Equal("bug", Assert.Single(reloaded.GetProperty("labels").EnumerateArray()).GetString());
            Assert.Equal(60, reloaded.GetProperty("intervalMinutes").GetInt32());
            var file = new ProjectSettingsService(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).Read().Config;
            Assert.Equal(value, file.Intake.Github.CloseOnMerge);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_github_issues_block_shows_the_close_on_merge_checkbox_and_saves_it(bool stored)
    {
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "intake-harness.mjs"));
        info.ArgumentList.Add(KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js"));
        info.ArgumentList.Add(stored ? "true" : "false");
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception) { return; }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await error);
            var result = JsonDocument.Parse(output).RootElement;

            Assert.StartsWith("GitHub issues", result.GetProperty("heading").GetString());
            Assert.Equal("Comment on and close the GitHub issue when its task reaches main", result.GetProperty("label").GetString());
            Assert.Equal(stored, result.GetProperty("checked").GetBoolean());
            Assert.Equal(!stored, result.GetProperty("sent").GetProperty("closeOnMerge").GetBoolean());
            Assert.Equal(30, result.GetProperty("sent").GetProperty("intervalMinutes").GetInt32());
        }
    }

    [Fact]
    public async Task Check_now_while_off_is_refused()
    {
        await using var ui = new UiFixture(issues: new Reader(Issue(1)));
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Url + "/check");

        Assert.NotEqual(HttpStatusCode.OK, status);
    }
}
