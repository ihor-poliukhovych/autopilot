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
    public async Task Check_now_starts_the_github_intake_automation_once_in_the_background()
    {
        await using var ui = new UiFixture(issues: new Reader(Issue(41), Issue(42)));
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets" });

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Url + "/check");

        Assert.Equal(HttpStatusCode.OK, status);
        var launched = Assert.Single(ui.Launcher.Launched);
        Assert.Contains("schedule", launched.Arguments);
        Assert.Contains("run", launched.Arguments);
        Assert.Contains("github-intake", launched.Arguments);
        // The pool is not involved and nothing is imported by the web process itself.
        Assert.Empty(new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true));
    }

    [Fact]
    public async Task Switching_the_intake_on_creates_the_automation_with_its_own_interval_and_off_removes_the_job()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets", intervalMinutes = 15 });

        var schedule = new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get("github-intake")!;
        Assert.Equal(Autopilot.Core.Scheduling.ScheduleKinds.GithubIntake, schedule.Kind);
        Assert.Equal(15, schedule.EveryMinutes);
        Assert.True(schedule.Enabled);
        Assert.Equal(15, Assert.Single(ui.Scheduler.Jobs.Values).EveryMinutes);

        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = false });

        Assert.Empty(ui.Scheduler.Jobs);
        Assert.False(new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get("github-intake")!.Enabled);
    }

    [Fact]
    public async Task Switching_the_automation_off_on_the_automations_page_turns_the_setting_off()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets" });

        await ui.PostAsync("/api/projects/demo/schedules/github-intake/off");

        var (_, view) = await ui.GetAsync(Url);
        Assert.False(view.GetProperty("enabled").GetBoolean());
        Assert.Empty(ui.Scheduler.Jobs);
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
