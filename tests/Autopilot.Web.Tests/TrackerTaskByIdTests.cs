using System.Net;
using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// A tracker project's page knows a work item by its tracker id. The detail endpoint finds the imported copy by
/// that id, and the detail says which id starts, triages and queues the item.
/// </summary>
public sealed class TrackerTaskByIdTests
{
    private static async Task<(UiFixture Ui, LocalTaskService Tasks)> TrackerProjectAsync()
    {
        var ui = new UiFixture();
        var (created, _) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.Equal(HttpStatusCode.Created, created);
        return (ui, new LocalTaskService(ui.Workspace, "shop"));
    }

    [Fact]
    public async Task An_imported_work_item_opens_by_its_tracker_id()
    {
        var (ui, tasks) = await TrackerProjectAsync();
        await using var _ = ui;
        tasks.Import(new TaskImport("8001", "First", "Body", [], false));
        tasks.Import(new TaskImport("8002", "Second", "Body", [], false));
        tasks.Import(new TaskImport("9001", "Third", "Body of the third", [], false, "https://tracker.example/9001"));

        var (status, body) = await ui.GetAsync("/api/projects/shop/tasks/9001");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Third", body.GetProperty("task").GetProperty("title").GetString());
        Assert.Equal(3, body.GetProperty("task").GetProperty("number").GetInt32());
        Assert.Equal("9001", body.GetProperty("workItemId").GetString());
        Assert.True(body.GetProperty("readOnly").GetBoolean());
        Assert.True(body.GetProperty("history").GetArrayLength() > 0);
    }

    [Fact]
    public async Task The_tracker_id_wins_over_the_number_of_another_copy()
    {
        var (ui, tasks) = await TrackerProjectAsync();
        await using var _ = ui;
        tasks.Import(new TaskImport("2", "Tracker item two", "Body", [], false));   // copy 1
        tasks.Import(new TaskImport("50", "Tracker item fifty", "Body", [], false)); // copy 2

        var (byTrackerId, two) = await ui.GetAsync("/api/projects/shop/tasks/2");
        var (byNumber, one) = await ui.GetAsync("/api/projects/shop/tasks/1");

        Assert.Equal(HttpStatusCode.OK, byTrackerId);
        Assert.Equal("Tracker item two", two.GetProperty("task").GetProperty("title").GetString());
        // No work item has tracker id 1, so 1 is the number of a copy.
        Assert.Equal(HttpStatusCode.OK, byNumber);
        Assert.Equal("Tracker item two", one.GetProperty("task").GetProperty("title").GetString());
        Assert.Equal("2", one.GetProperty("workItemId").GetString());
    }

    [Fact]
    public async Task A_work_item_that_is_not_imported_answers_with_the_tracker_note()
    {
        var (ui, tasks) = await TrackerProjectAsync();
        await using var _ = ui;
        tasks.Import(new TaskImport("9001", "Imported", "Body", [], false));

        var (status, body) = await ui.GetAsync("/api/projects/shop/tasks/777");

        Assert.Equal(HttpStatusCode.NotFound, status);
        var error = body.GetProperty("error").GetString();
        // The page shows this message as a quiet note (TRACKER_NOTE in js/tasks.js), not as a red banner.
        Assert.Matches("(?i)live in its tracker", error);
        Assert.Contains("777", error);
        Assert.Matches("TRACKER_NOTE = /live in its tracker/i", File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js")));
    }

    [Fact]
    public async Task The_detail_carries_the_triage_stored_under_the_tracker_id()
    {
        var (ui, tasks) = await TrackerProjectAsync();
        await using var _ = ui;
        tasks.Import(new TaskImport("8001", "Other", "Body", [], false));
        tasks.Import(new TaskImport("9001", "Asked", "Body", [], false));
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("shop"));
        await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(2)!) with { Id = "9001" },
            new TriageResult(TriageLabel.AgentReady, "Clear.", [], RiskLevel.Low), CancellationToken.None);

        var (_, asked) = await ui.GetAsync("/api/projects/shop/tasks/9001");
        var (_, other) = await ui.GetAsync("/api/projects/shop/tasks/8001");

        Assert.Equal("agent-ready", asked.GetProperty("triage").GetProperty("label").GetString());
        Assert.False(asked.GetProperty("triage").GetProperty("stale").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, other.GetProperty("triage").ValueKind);
    }

    [Fact]
    public async Task Start_and_triage_run_the_work_item_by_its_tracker_id()
    {
        var (ui, tasks) = await TrackerProjectAsync();
        await using var _ = ui;
        tasks.Import(new TaskImport("9001", "Run me", "Body", [], false));
        var (_, detail) = await ui.GetAsync("/api/projects/shop/tasks/9001");
        var id = detail.GetProperty("workItemId").GetString();

        var (started, _) = await ui.PostAsync($"/api/projects/shop/tasks/{id}/start");
        var (triaged, _) = await ui.PostAsync($"/api/projects/shop/tasks/{id}/triage");

        Assert.Equal(HttpStatusCode.OK, started);
        Assert.Equal(HttpStatusCode.Accepted, triaged);
        Assert.Equal(2, ui.Launcher.Launched.Count);
        Assert.Equal(["implement", "9001"], ui.Launcher.Launched[0].Arguments.Take(2));
        Assert.Equal(["triage", "9001"], ui.Launcher.Launched[1].Arguments.Take(2));
        Assert.All(ui.Launcher.Launched, l => Assert.Contains("shop", l.Arguments));
    }

    [Fact]
    public async Task A_local_task_is_its_own_work_item_and_stays_editable()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("Local task");

        var (status, body) = await ui.GetAsync("/api/projects/demo/tasks/1");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("1", body.GetProperty("workItemId").GetString());
        Assert.False(body.GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public void The_panel_shows_a_tracker_item_by_its_work_item_id_and_does_not_offer_to_change_it()
    {
        var js = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        Assert.Contains("const wid = detail.workItemId ?? t.id;", js);
        Assert.Contains("const locked = !!detail.readOnly;", js);
        Assert.Contains("`#${wid} ${t.title}`", js);
        Assert.Contains("locked ? null : modelPanel(", js);
        Assert.Contains("commentsSection(detail.comments, locked ? null : ", js);
        Assert.Contains("editing && !locked", js);
    }

    [Fact]
    public async Task A_local_project_still_opens_a_task_by_its_number_and_has_no_tracker_note()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("One");
        tasks.Add("Two");
        tasks.Add("Three");

        var (found, body) = await ui.GetAsync("/api/projects/demo/tasks/3");
        var (missing, error) = await ui.GetAsync("/api/projects/demo/tasks/99");

        Assert.Equal(HttpStatusCode.OK, found);
        Assert.Equal("Three", body.GetProperty("task").GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing);
        Assert.Equal("There is no task 99.", error.GetProperty("error").GetString());
        Assert.False(error.TryGetProperty("url", out var _u));
    }

    [Fact]
    public async Task A_not_imported_work_item_without_a_known_page_answers_without_a_url()
    {
        var (ui, _) = await TrackerProjectAsync();
        await using var _ = ui;

        var (status, body) = await ui.GetAsync("/api/projects/shop/tasks/777");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("Work item 777 is not imported yet. The tasks of this project live in its tracker.", body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("url", out var _u));
    }

    [Fact]
    public void The_not_imported_card_links_to_the_tracker_and_other_errors_stay_a_banner()
    {
        var js = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        var api = File.ReadAllText(WwwrootFiles.FullPath("js/api.js"));
        Assert.Contains("this.url = url ?? null;", api);
        Assert.Contains("class: 'bt p', href: e.url, target: '_blank', rel: 'noopener noreferrer', 'data-part': 'tracker-open'", js);
        Assert.Contains("e.url ? h('a'", js);
        Assert.Contains("'data-part': 'tracker-empty'", js);
        Assert.Contains("class: 'banner bad'", js);
    }
}
