using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.Core.Settings;

namespace Autopilot.Web.Tests;

/// <summary>Releases (task 198): with two releases defined, the lists and the counters follow the selection.</summary>
public sealed class ReleaseSelectorApiTests
{
    private const string Base = "/api/projects/demo";

    private static async Task<UiFixture> WithTwoReleasesAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var project = new ProjectRegistry(ui.Workspace).Get("demo")!;
        new ProjectSettingsService(project.RepositoryFolder, ui.Workspace.ProjectFolder("demo")).Save(JsonNode.Parse("""
            { "releases": { "defaultForNewTasks": "B", "items": [
              { "name": "A", "branch": "release/A", "state": "current" },
              { "name": "B", "branch": "release/B", "state": "upcoming" } ] } }
            """)!.AsObject());
        await ui.PostAsync(Base + "/tasks", new { title = "In A", labels = new[] { "release:A" } });
        await ui.PostAsync(Base + "/tasks", new { title = "In B", labels = new[] { "release:B" } });
        await ui.PostAsync(Base + "/tasks", new { title = "Also in B", labels = new[] { "release:B" } });
        return ui;
    }

    private static string[] Titles(JsonElement list) =>
        [.. list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).Order()];

    [Fact]
    public async Task The_releases_endpoint_lists_each_release_with_its_open_tasks_and_the_current_one()
    {
        await using var ui = await WithTwoReleasesAsync();
        await ui.PostAsync(Base + "/tasks", new { title = "Loose", labels = new[] { "release:none-such" } });

        var (status, body) = await ui.GetAsync(Base + "/releases");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("A", body.GetProperty("current").GetString());
        Assert.Equal("B", body.GetProperty("defaultForNewTasks").GetString());
        var releases = body.GetProperty("releases").EnumerateArray().ToArray();
        Assert.Equal(["A", "B"], releases.Select(r => r.GetProperty("name").GetString()!).ToArray());
        Assert.Equal(["release/A", "release/B"], releases.Select(r => r.GetProperty("branch").GetString()!).ToArray());
        Assert.Equal([1, 2], releases.Select(r => r.GetProperty("openTasks").GetInt32()).ToArray());
        Assert.Equal(1, body.GetProperty("withoutRelease").GetInt32());
    }

    [Fact]
    public async Task The_task_list_and_its_counters_follow_the_selected_release()
    {
        await using var ui = await WithTwoReleasesAsync();

        var all = (await ui.GetAsync(Base + "/tasks")).Body;
        var a = (await ui.GetAsync(Base + "/tasks?release=A")).Body;
        var b = (await ui.GetAsync(Base + "/tasks?release=B")).Body;
        var everything = (await ui.GetAsync(Base + "/tasks?release=all")).Body;
        var none = (await ui.GetAsync(Base + "/tasks?release=none")).Body;

        Assert.Equal(3, all.GetProperty("items").GetArrayLength());
        Assert.Equal(["In A"], Titles(a));
        Assert.Equal(["Also in B", "In B"], Titles(b));
        Assert.Equal(3, everything.GetProperty("items").GetArrayLength());
        Assert.Empty(Titles(none));
        Assert.Equal(1, a.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(2, b.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(3, all.GetProperty("counts").GetProperty("all").GetInt32());
    }

    [Fact]
    public async Task The_task_tree_keeps_only_the_tasks_of_the_release_and_the_groups_that_still_hold_one()
    {
        await using var ui = await WithTwoReleasesAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var group = tasks.Add("Group");
        var a = tasks.List().First(t => t.Title == "In A");
        var b = tasks.List().First(t => t.Title == "In B");
        tasks.SetParent(a.Number, group.Number);
        tasks.SetParent(b.Number, group.Number);

        var forA = (await ui.GetAsync(Base + "/tasks/tree?release=A")).Body;

        var titles = new List<string>();
        void Walk(JsonElement n) { titles.Add(n.GetProperty("title").GetString()!); foreach (var c in n.GetProperty("children").EnumerateArray()) Walk(c); }
        foreach (var n in forA.EnumerateArray()) Walk(n);
        Assert.Equal(["Group", "In A"], titles.Order().ToArray());

        var none = (await ui.GetAsync(Base + "/tasks/tree?release=none")).Body;
        Assert.DoesNotContain(none.EnumerateArray(), n => n.GetProperty("title").GetString() == "Group");
    }

    [Fact]
    public async Task Insights_count_only_the_runs_and_decisions_of_the_selected_release()
    {
        await using var ui = await WithTwoReleasesAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var a = tasks.List().First(t => t.Title == "In A");
        var b = tasks.List().First(t => t.Title == "In B");
        var loose = tasks.Add("Loose");
        var steps = new AgentRunStore(ui.Workspace, "demo");
        var runs = new RunStore(ui.Workspace, "demo");
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        foreach (var (task, input) in new[] { (a, 100), (b, 20), (loose, 3) })
        {
            var step = steps.Start(task.Id, AgentRunRoles.Implementer, 1, 1, "pool-" + task.Id, at);
            steps.Finish(step, at.AddMinutes(1), true, new TokenUsage(input, 0, 0, 0), input / 100m, "model-" + task.Id, null);
            var run = runs.Record(new ImplementResult(task.Id, ImplementOutcome.Published, "done"), at);
            runs.RecordDecision(run.Id, HumanDecision.Merged);
        }

        // A closed task keeps its release.
        tasks.Close(a.Number);

        async Task<JsonElement> InsightsAsync(string query) => (await ui.GetAsync(Base + "/insights" + query)).Body;
        static long Tokens(JsonElement v) => v.GetProperty("total").GetProperty("tokens").GetInt64();
        static string Keys(JsonElement v, string group) => string.Join(',', v.GetProperty(group).EnumerateArray().Select(l => l.GetProperty("key").GetString()).Order());
        static string Metric(JsonElement v, string id) => v.GetProperty("quality").EnumerateArray().First(m => m.GetProperty("id").GetString() == id).GetProperty("values").GetRawText();

        var forA = await InsightsAsync("?release=A");
        var none = await InsightsAsync("?release=none");
        var all = await InsightsAsync("?release=all");
        var plain = await InsightsAsync(string.Empty);

        Assert.Equal(100, Tokens(forA));
        Assert.Equal(a.Id, Keys(forA, "tasks"));
        Assert.Equal("model-" + a.Id, Keys(forA, "models"));
        Assert.Equal("pool-" + a.Id, Keys(forA, "poolRuns"));
        Assert.Equal(1, Assert.Single(forA.GetProperty("roles").EnumerateArray()).GetProperty("calls").GetInt32());
        Assert.Equal(3, Tokens(none));
        Assert.Equal(loose.Id, Keys(none, "tasks"));
        Assert.Equal(123, Tokens(all));
        Assert.Equal(123, Tokens(plain));
        Assert.Equal(Metric(plain, "cost-per-merged-task"), Metric(all, "cost-per-merged-task"));
        Assert.NotEqual(Metric(all, "cost-per-merged-task"), Metric(forA, "cost-per-merged-task"));
        Assert.NotEqual(Metric(forA, "cost-per-merged-task"), Metric(none, "cost-per-merged-task"));
    }

    [Fact]
    public async Task A_new_task_gets_the_default_release_unless_it_names_one()
    {
        await using var ui = await WithTwoReleasesAsync();

        await ui.PostAsync(Base + "/tasks", new { title = "Fresh" });
        await ui.PostAsync(Base + "/tasks", new { title = "Fresh in A", labels = new[] { "release:A" } });

        var b = (await ui.GetAsync(Base + "/tasks?release=B")).Body;
        var a = (await ui.GetAsync(Base + "/tasks?release=A")).Body;
        Assert.Contains("Fresh", Titles(b));
        Assert.DoesNotContain("Fresh", Titles(a));
        Assert.Contains("Fresh in A", Titles(a));
    }

    [Fact]
    public async Task Selecting_a_release_never_starts_or_changes_a_run()
    {
        await using var ui = await WithTwoReleasesAsync();

        foreach (var release in new[] { "A", "B", "none", "all" })
        {
            await ui.GetAsync(Base + "/tasks?release=" + release);
            await ui.GetAsync(Base + "/inbox?release=" + release);
            await ui.GetAsync(Base + "/pool?release=" + release);
            await ui.GetAsync(Base + "/releases");
        }

        Assert.Empty(ui.Launcher.Launched);
        Assert.Empty(new Autopilot.Core.Jobs.JobService(ui.Workspace, "demo").List());
    }

    [Fact]
    public async Task A_project_without_releases_answers_as_before()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync(Base + "/tasks", new { title = "Plain" });

        var (_, releases) = await ui.GetAsync(Base + "/releases");
        var list = (await ui.GetAsync(Base + "/tasks")).Body;

        Assert.Equal(0, releases.GetProperty("releases").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, releases.GetProperty("current").ValueKind);
        Assert.Equal(["Plain"], Titles(list));
    }

    [Fact]
    public async Task A_wrong_release_definition_is_refused_when_the_settings_are_saved()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var project = new ProjectRegistry(ui.Workspace).Get("demo")!;
        var settings = new ProjectSettingsService(project.RepositoryFolder, ui.Workspace.ProjectFolder("demo"));

        var ex = Assert.Throws<SettingsInvalidException>(() => settings.Save(JsonNode.Parse("""{ "releases": { "items": [ { "name": "A" } ] } }""")!.AsObject()));

        Assert.Contains(ex.Problems, p => p.Contains("branch is empty", StringComparison.Ordinal));
    }
}
