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

    private sealed class ViewReader(GitHubIssue? live) : IGitHubIssueReader
    {
        public Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) => Task.FromResult<IReadOnlyList<GitHubIssue>>([]);

        public Task<GitHubIssue> GetIssueAsync(string repository, int number, CancellationToken ct) =>
            live is null ? throw new IntakeReadException("gh is down") : Task.FromResult(live);
    }

    [Fact]
    public async Task A_skipped_issue_card_carries_link_author_and_a_cut_plain_text_and_import_reads_the_issue_live_or_says_the_stored_text_was_used()
    {
        var longText = "<!-- hidden -->" + new string('x', 5000);
        await using var ui = new UiFixture(issues: new ViewReader(new GitHubIssue(41, "Live title", "live text", ["bug"], "https://github.com/acme/widgets/issues/41", "ann")));
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets" });
        var store = new SkippedIssueStore(ui.Workspace, "demo");
        var now = DateTimeOffset.UtcNow;
        store.Record("acme/widgets", new GitHubIssue(41, "Old title", longText, [], "https://github.com/acme/widgets/issues/41", "robo", true), now);
        store.Record("acme/widgets", new GitHubIssue(42, "Other", "<b>bold</b> text", [], "http://evil.example/42", "ann"), now);

        var (_, inbox) = await ui.GetAsync("/api/projects/demo/inbox");

        var cards = inbox.EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "skipped-issue").ToList();
        var first = cards.Single(c => c.GetProperty("id").GetString() == "41");
        Assert.Equal("https://github.com/acme/widgets/issues/41", first.GetProperty("issueUrl").GetString());
        Assert.Equal("robo", first.GetProperty("issueAuthor").GetString());
        Assert.True(first.GetProperty("issueAuthorIsBot").GetBoolean());
        var excerpt = first.GetProperty("issueExcerpt").GetString()!;
        Assert.DoesNotContain("hidden", excerpt, StringComparison.Ordinal);
        Assert.EndsWith(IssueText.CutMarker, excerpt, StringComparison.Ordinal);
        Assert.True(excerpt.Length < IssueText.MaxExcerptLength + 20);
        var second = cards.Single(c => c.GetProperty("id").GetString() == "42");
        Assert.Equal(JsonValueKind.Null, second.GetProperty("issueUrl").ValueKind);
        Assert.Equal("<b>bold</b> text", second.GetProperty("issueExcerpt").GetString());

        // Import takes the issue as it is on GitHub now.
        var (liveStatus, liveAnswer) = await ui.PostAsync("/api/projects/demo/inbox/skipped-issue/41/import");
        Assert.Equal(HttpStatusCode.OK, liveStatus);
        Assert.False(liveAnswer.GetProperty("usedStoredText").GetBoolean());
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var imported = tasks.List(includeClosed: true).Single();
        Assert.Equal("Live title", imported.Title);
        Assert.Contains("live text", imported.Body, StringComparison.Ordinal);

        // GitHub cannot be read: the stored text is used and the answer says so.
        await using var down = new UiFixture(issues: new ViewReader(null));
        await down.CreateProjectAsync();
        await down.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets" });
        new SkippedIssueStore(down.Workspace, "demo").Record("acme/widgets", new GitHubIssue(43, "Stored title", "stored text", [], "", "ann"), now);
        var (_, stored) = await down.PostAsync("/api/projects/demo/inbox/skipped-issue/43/import");
        Assert.True(stored.GetProperty("usedStoredText").GetBoolean());
        var task = new LocalTaskService(down.Workspace, "demo").List(includeClosed: true).Single();
        Assert.Equal("Stored title", task.Title);
        Assert.Contains("stored text", task.Body, StringComparison.Ordinal);
    }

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
    public async Task The_http_task_source_panel_shows_the_last_check_and_counts_without_the_token_and_a_create_goes_to_the_source()
    {
        const string token = "panel-token-value-1185";
        const string variable = "AUTOPILOT_TASKSOURCE_TEST_1185";
        var source = "http://127.0.0.1:1/api/task-source/v1"; // nothing listens: every call fails at once
        Environment.SetEnvironmentVariable(variable, token);
        try
        {
            await using var ui = new UiFixture();
            await ui.CreateProjectAsync();
            const string http = "/api/projects/demo/intake-http";

            var (_, off) = await ui.GetAsync(http);
            Assert.False(off.GetProperty("enabled").GetBoolean());
            var (refusedOff, _) = await ui.SendAsync(HttpMethod.Post, http + "/check");
            Assert.NotEqual(HttpStatusCode.OK, refusedOff); // off: no call is made

            var (saved, view) = await ui.SendAsync(HttpMethod.Put, http, new { enabled = true, url = source, project = "shop", runner = "desk-1", tokenEnvVar = variable });
            Assert.Equal(HttpStatusCode.OK, saved);
            Assert.True(view.GetProperty("tokenAvailable").GetBoolean());
            // Saving the intake installs the write-back schedule that posts the triage reason and the final comment.
            var writeBack = new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get(Autopilot.Core.Scheduling.ScheduleKinds.SourceWriteBackId)!;
            Assert.Equal(Autopilot.Core.Scheduling.ScheduleKinds.SourceWriteBack, writeBack.Kind);
            Assert.True(writeBack.Enabled);
            // And the intake that takes in the ready tasks while no pool runs.
            var intake = new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get(Autopilot.Core.Scheduling.ScheduleKinds.HttpIntakeId)!;
            Assert.Equal(Autopilot.Core.Scheduling.ScheduleKinds.HttpIntake, intake.Kind);
            Assert.True(intake.Enabled);
            Assert.Contains(ui.Scheduler.Jobs.Values, j => j.Command.Contains("schedule run task-source-intake", StringComparison.Ordinal));
            new LocalTaskService(ui.Workspace, "demo").Import(new TaskImport("tasksource:t-1", "From the source", "", [], false, null, 7));

            var (checkedStatus, after) = await ui.SendAsync(HttpMethod.Post, http + "/check");
            Assert.Equal(HttpStatusCode.OK, checkedStatus);
            Assert.StartsWith("Could not check", after.GetProperty("last").GetProperty("note").GetString(), StringComparison.Ordinal);
            Assert.Equal(1, after.GetProperty("taken").GetInt32());
            Assert.Equal(1, after.GetProperty("claimsHeld").GetInt32());
            Assert.Equal(variable, after.GetProperty("tokenEnvVar").GetString());

            // The task is created in the source, never only here: the refusal names the source's address.
            var (created, problem) = await ui.SendAsync(HttpMethod.Post, "/api/projects/demo/tasks", new { title = "A new task", body = "text" });
            Assert.NotEqual(HttpStatusCode.OK, created);
            Assert.Contains(source, problem.ToString(), StringComparison.Ordinal);
            Assert.Single(new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true));

            // The token is in no setting, view, error or task text.
            var settingsFile = Directory.EnumerateFiles(ui.RepoFolder, "autopilot.json", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(ui.Workspace.Root, "autopilot.json", SearchOption.AllDirectories));
            Assert.All(settingsFile, f => Assert.DoesNotContain(token, File.ReadAllText(f), StringComparison.Ordinal));
            foreach (var text in new[] { view.ToString(), after.ToString(), problem.ToString(), JsonSerializer.Serialize(new LocalTaskService(ui.Workspace, "demo").Show(7)) })
            {
                Assert.DoesNotContain(token, text, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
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
    public async Task The_job_written_after_a_settings_save_has_a_working_directory_and_the_program_the_cli_would_use()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets", intervalMinutes = 60 });

        var job = Assert.Single(ui.Scheduler.Jobs.Values);
        Assert.False(string.IsNullOrWhiteSpace(job.WorkingDirectory));
        Assert.Equal(ui.Workspace.Root, job.WorkingDirectory);
        var xml = Autopilot.Core.Scheduling.WindowsTaskScheduler.DefinitionXml(job, DateTime.Now);
        Assert.Contains($"<WorkingDirectory>{ui.Workspace.Root}</WorkingDirectory>", xml);
        // The same builder the CLI uses gives the same line for the same program, project and workspace.
        Assert.Equal(Autopilot.Core.Scheduling.JobDefaults.CommandLine("autopilot", [], "demo", ui.Workspace.Root) + " schedule run github-intake --scheduled", job.Command);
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
    public async Task Auto_queue_defaults_to_master_is_saved_to_the_file_and_a_wrong_value_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (_, before) = await ui.GetAsync(Url);
        Assert.Equal("master", before.GetProperty("autoQueue").GetString());
        await ui.SendAsync(HttpMethod.Put, Url, new { enabled = true, repository = "acme/widgets" });

        var (status, saved) = await ui.SendAsync(HttpMethod.Put, Url, new { autoQueue = "agent-ready" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("agent-ready", saved.GetProperty("autoQueue").GetString());
        var file = new ProjectSettingsService(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).Read().Config;
        Assert.Equal("agent-ready", file.Intake.Github.AutoQueue);
        var (bad, _) = await ui.SendAsync(HttpMethod.Put, Url, new { autoQueue = "always" });
        Assert.NotEqual(HttpStatusCode.OK, bad);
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
    [InlineData("on")]
    [InlineData("off")]
    public async Task The_github_issues_block_shows_the_write_back_mode_and_the_last_result_and_saves_the_mode(string stored)
    {
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true };
        info.ArgumentList.Add(KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "intake-harness.mjs"));
        info.ArgumentList.Add(KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js"));
        info.ArgumentList.Add(stored);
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
            Assert.StartsWith("Write back to the source", result.GetProperty("label").GetString());
            Assert.Equal(3, result.GetProperty("options").GetInt32());
            Assert.Contains("gh issue close failed", result.GetProperty("last").GetString());
            Assert.Equal(stored == "on" ? "off" : "on", result.GetProperty("sent").GetProperty("writeBack").GetString());
            Assert.Equal(30, result.GetProperty("sent").GetProperty("intervalMinutes").GetInt32());
        }
    }

    private const string AdoUrl = "/api/projects/demo/intake-ado";

    [Fact]
    public async Task The_azure_devops_intake_is_off_by_default_with_no_automation_and_always_sends_the_auto_queue_choices()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.GetAsync(AdoUrl);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(view.GetProperty("enabled").GetBoolean());
        Assert.Equal(30, view.GetProperty("intervalMinutes").GetInt32());
        Assert.Equal("master", view.GetProperty("autoQueue").GetString());
        Assert.Equal(3, view.GetProperty("autoQueueChoices").GetArrayLength());
        Assert.Null(new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get("ado-intake"));
        Assert.Empty(ui.Scheduler.Jobs);
    }

    [Fact]
    public async Task Switching_the_azure_devops_intake_on_creates_the_automation_and_its_job_and_off_removes_both()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        await ui.SendAsync(HttpMethod.Put, AdoUrl, new { enabled = true, intervalMinutes = 15, autoQueue = "agent-ready" });

        var schedule = new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get("ado-intake")!;
        Assert.Equal(Autopilot.Core.Scheduling.ScheduleKinds.AdoIntake, schedule.Kind);
        Assert.Equal(15, schedule.EveryMinutes);
        Assert.Equal(15, Assert.Single(ui.Scheduler.Jobs.Values).EveryMinutes);
        var file = new ProjectSettingsService(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).Read().Config;
        Assert.Equal("agent-ready", file.Intake.AzureDevOps.AutoQueue);

        var (bad, _) = await ui.SendAsync(HttpMethod.Put, AdoUrl, new { intervalMinutes = 2 });
        Assert.NotEqual(HttpStatusCode.OK, bad);

        await ui.SendAsync(HttpMethod.Put, AdoUrl, new { enabled = false });

        Assert.Empty(ui.Scheduler.Jobs);
        Assert.Null(new Autopilot.Core.Scheduling.PromptScheduleStore(ui.Workspace, "demo").Get("ado-intake"));
    }

    [Fact]
    public async Task Azure_devops_check_now_starts_the_automation_and_is_refused_while_off()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (off, _) = await ui.SendAsync(HttpMethod.Post, AdoUrl + "/check");
        Assert.NotEqual(HttpStatusCode.OK, off);
        await ui.SendAsync(HttpMethod.Put, AdoUrl, new { enabled = true });

        var (status, _) = await ui.SendAsync(HttpMethod.Post, AdoUrl + "/check");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("ado-intake", Assert.Single(ui.Launcher.Launched).Arguments);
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
