using System.Net;
using System.Text.Json;
using Autopilot.Core.Intake;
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
    public async Task Check_now_while_off_is_refused()
    {
        await using var ui = new UiFixture(issues: new Reader(Issue(1)));
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Url + "/check");

        Assert.NotEqual(HttpStatusCode.OK, status);
    }
}
