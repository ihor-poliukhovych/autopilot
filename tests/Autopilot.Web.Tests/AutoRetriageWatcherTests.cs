using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Task 842: when the site sees a new triage prompt version it queues one re-triage job for the stale questions.</summary>
public sealed class AutoRetriageWatcherTests
{
    private static readonly TriageResult Question = new(TriageLabel.NeedsHuman, "Which order?", [], RiskLevel.Low, ["by name", "by date"], 0);

    private static async Task AddStaleQuestionAsync(UiFixture ui)
    {
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Sort it", "Sort the list.");
        var item = LocalTaskWorkItemSource.ToItem(task);
        var store = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await store.SaveAsync(item, Question, CancellationToken.None);
        var record = (await store.LoadRecordAsync(item.Id, CancellationToken.None))! with { PromptVersion = "old-version" };
        await File.WriteAllTextAsync(store.JsonPath(item.Id), JsonSerializer.Serialize(record, ConfigLoader.JsonOptions));
    }

    private static AutoRetriageWatcher Watcher(UiFixture ui, string version) => new(ui.Options, new ProjectScopes(ui.Options), version);

    [Fact]
    public async Task A_new_version_starts_one_retriage_job_and_the_next_look_starts_none()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await AddStaleQuestionAsync(ui);

        Assert.Equal(["demo"], await Watcher(ui, "v1").CheckAsync(CancellationToken.None));

        var launched = Assert.Single(ui.Launcher.Launched);
        Assert.Equal(["inbox", "retriage-stale"], launched.Arguments.Take(2));
        Assert.Contains("--job", launched.Arguments);
        var job = Assert.Single(new JobService(ui.Workspace, "demo").List());
        Assert.Equal(JobKinds.RetriageStale, job.Kind);

        Assert.Empty(await Watcher(ui, "v1").CheckAsync(CancellationToken.None));
        Assert.Single(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Nothing_starts_when_no_question_is_stale()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("Sort it", "Sort the list.");

        Assert.Empty(await Watcher(ui, "v1").CheckAsync(CancellationToken.None));
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Nothing_starts_with_the_setting_off()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await AddStaleQuestionAsync(ui);
        new Autopilot.Core.Settings.ProjectSettingsService(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"))
            .Save(new System.Text.Json.Nodes.JsonObject { ["triage"] = new System.Text.Json.Nodes.JsonObject { ["autoRetriageOnRulesChange"] = false } });

        Assert.Empty(await Watcher(ui, "v1").CheckAsync(CancellationToken.None));
        Assert.Empty(ui.Launcher.Launched);
    }
}
