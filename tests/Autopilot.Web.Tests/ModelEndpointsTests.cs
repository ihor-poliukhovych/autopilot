using System.Net;
using System.Text.Json;
using Autopilot.Core.Models;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The model and effort endpoints of the project, the pool and a task (task 315): read with sources, save, reject.</summary>
public sealed class ModelEndpointsTests
{
    private const string Project = "/api/projects/demo/models";
    private const string Pool = "/api/projects/demo/pool/models";

    private static string Known => KnownModels.Default.Ids[0];

    private static JsonElement Role(JsonElement view, string role) =>
        view.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("role").GetString() == role);

    [Fact]
    public async Task Project_read_names_the_default_source_for_every_role()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.GetAsync(Project);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(4, view.GetProperty("roles").GetArrayLength());
        foreach (var r in view.GetProperty("roles").EnumerateArray())
        {
            Assert.Equal("default", r.GetProperty("modelSource").GetString());
            Assert.Equal("default", r.GetProperty("effortSource").GetString());
        }
    }

    [Fact]
    public async Task Saving_the_project_model_and_effort_shows_the_project_as_the_source()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.SendAsync(HttpMethod.Put, Project, new { model = Known, effort = "high" });

        Assert.Equal(HttpStatusCode.OK, status);
        var triage = Role(view, "triage");
        Assert.Equal(Known, triage.GetProperty("model").GetString());
        Assert.Equal("project", triage.GetProperty("modelSource").GetString());
        Assert.Equal("high", triage.GetProperty("effort").GetString());
        Assert.Equal("project", triage.GetProperty("effortSource").GetString());
        var (_, again) = await ui.GetAsync(Project);
        Assert.Equal(Known, again.GetProperty("model").GetString());
    }

    [Fact]
    public async Task A_model_is_stored_with_the_spelling_of_the_known_list()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.SendAsync(HttpMethod.Put, Project, new { model = "  " + Known.ToUpperInvariant() + " ", effort = "HIGH" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Known, view.GetProperty("model").GetString());
        Assert.Equal("high", view.GetProperty("effort").GetString());
    }

    [Fact]
    public async Task A_role_model_shows_as_project_for_that_role_only()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, view) = await ui.SendAsync(HttpMethod.Put, Project, new { reviewer = Known });

        Assert.Equal("project", Role(view, "reviewer").GetProperty("modelSource").GetString());
        Assert.Equal("default", Role(view, "implementer").GetProperty("modelSource").GetString());
    }

    [Fact]
    public async Task An_unknown_model_or_effort_is_rejected_with_a_message_and_not_saved()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.SendAsync(HttpMethod.Put, Project, new { model = "no-such-model", effort = "extreme" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var text = body.GetRawText();
        Assert.Contains("no-such-model", text);
        Assert.Contains("extreme", text);
        var (_, view) = await ui.GetAsync(Project);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("model").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("effort").ValueKind);
    }

    [Fact]
    public async Task The_pool_level_beats_the_project_level()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var other = KnownModels.Default.Ids.First(id => id != Known);
        await ui.SendAsync(HttpMethod.Put, Project, new { model = Known });

        var (status, view) = await ui.SendAsync(HttpMethod.Put, Pool, new { model = other, effort = "low" });

        Assert.Equal(HttpStatusCode.OK, status);
        var implementer = Role(view, "implementer");
        Assert.Equal(other, implementer.GetProperty("model").GetString());
        Assert.Equal("pool", implementer.GetProperty("modelSource").GetString());
        Assert.Equal("pool", implementer.GetProperty("effortSource").GetString());
    }

    [Fact]
    public async Task An_invalid_pool_value_is_rejected_and_not_saved()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Pool, new { model = "bogus" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var (_, view) = await ui.GetAsync(Pool);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("model").ValueKind);
    }

    [Fact]
    public async Task Task_labels_give_the_task_source_and_replace_the_old_label_of_the_same_kind()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var number = tasks.Add("a task").Number;
        var other = KnownModels.Default.Ids.First(id => id != Known);
        tasks.ChangeLabels(number, ["model:" + other, "effort:low", "keep"], []);
        var url = $"/api/projects/demo/tasks/{number}/models";

        var (status, view) = await ui.SendAsync(HttpMethod.Put, url, new { model = Known.ToUpperInvariant(), effort = "high" });

        Assert.Equal(HttpStatusCode.OK, status);
        var labels = tasks.Get(number)!.Labels;
        Assert.Equal(["effort:high", "keep", "model:" + Known], labels.OrderBy(l => l, StringComparer.Ordinal));
        var role = Role(view, "implementer");
        Assert.Equal(Known, role.GetProperty("model").GetString());
        Assert.Equal("task", role.GetProperty("modelSource").GetString());
        Assert.Equal("task", role.GetProperty("effortSource").GetString());
    }

    [Fact]
    public async Task An_empty_value_removes_the_task_label()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var number = tasks.Add("a task").Number;
        tasks.ChangeLabels(number, ["model:" + Known], []);

        var (_, view) = await ui.SendAsync(HttpMethod.Put, $"/api/projects/demo/tasks/{number}/models", new { model = "" });

        Assert.DoesNotContain(tasks.Get(number)!.Labels, l => l.StartsWith("model:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("default", Role(view, "implementer").GetProperty("modelSource").GetString());
    }

    [Fact]
    public async Task An_invalid_task_value_is_rejected_and_the_labels_stay()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var number = tasks.Add("a task").Number;
        tasks.ChangeLabels(number, ["model:" + Known], []);

        var (status, _) = await ui.SendAsync(HttpMethod.Put, $"/api/projects/demo/tasks/{number}/models", new { model = "bogus" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("model:" + Known, tasks.Get(number)!.Labels);
    }

    [Fact]
    public async Task Invalid_labels_on_a_task_show_as_resolver_problems()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var number = tasks.Add("a task").Number;
        tasks.ChangeLabels(number, ["model:bogus", "effort:extreme"], []);

        var (status, view) = await ui.GetAsync($"/api/projects/demo/tasks/{number}/models");

        Assert.Equal(HttpStatusCode.OK, status);
        var problems = view.GetProperty("problems").EnumerateArray().Select(p => p.GetString()).ToList();
        Assert.Contains(problems, p => p!.Contains("bogus"));
        Assert.Contains(problems, p => p!.Contains("extreme"));
        Assert.Equal("default", Role(view, "implementer").GetProperty("modelSource").GetString());
    }
}
