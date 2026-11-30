using System.Net;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>PUT /tasks/{number}: all fields in one request, the version check and the old three-field shape.</summary>
public sealed class TaskSaveApiTests
{
    private const string Tasks = "/api/projects/demo/tasks";

    private static async Task<UiFixture> WithTasksAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync(Tasks, new { title = "Parent" });
        await ui.PostAsync(Tasks, new { title = "Child", body = "Text", labels = new[] { "a" } });
        return ui;
    }

    [Fact]
    public async Task One_request_saves_title_text_labels_paths_parent_and_state()
    {
        await using var ui = await WithTasksAsync();
        var (status, view) = await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new
        {
            title = "New", body = "New text", labels = new[] { "b", "c" }, paths = new[] { "src/X/**", "tests/X/**" }, parent = 1, state = "closed",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var task = new LocalTaskService(ui.Workspace, "demo").Get(2)!;
        Assert.Equal("New", task.Title);
        Assert.Equal(["b", "c"], task.Labels.Order());
        Assert.Equal(["src/X/**", "tests/X/**"], PoolTaskHints.PathsFrom(task.Body));
        Assert.StartsWith("New text", task.Body);
        Assert.Equal(1, task.ParentNumber);
        Assert.True(task.Closed);
        Assert.Equal(task.Title, view.GetProperty("task").GetProperty("title").GetString());
        Assert.Equal(new LocalTaskService(ui.Workspace, "demo").Version(2), view.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task State_open_reopens_and_any_other_state_is_400()
    {
        await using var ui = await WithTasksAsync();
        await ui.PostAsync(Tasks + "/2/close");
        var (reopened, _) = await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { state = "open" });
        Assert.Equal(HttpStatusCode.OK, reopened);
        Assert.False(new LocalTaskService(ui.Workspace, "demo").Get(2)!.Closed);

        var (bad, _) = await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { state = "done" });
        Assert.Equal(HttpStatusCode.BadRequest, bad);
    }

    [Fact]
    public async Task Parent_zero_clears_the_parent()
    {
        await using var ui = await WithTasksAsync();
        await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { parent = 1 });
        await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { parent = 0 });
        Assert.Null(new LocalTaskService(ui.Workspace, "demo").Get(2)!.ParentNumber);
    }

    [Fact]
    public async Task A_stale_version_is_409_with_the_current_version_and_changes_nothing()
    {
        await using var ui = await WithTasksAsync();
        var (_, loaded) = await ui.GetAsync(Tasks + "/2");
        var yours = loaded.GetProperty("version").GetInt32();
        await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { title = "Someone else" });
        var current = new LocalTaskService(ui.Workspace, "demo").Version(2);

        var (status, body) = await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { title = "Mine", paths = new[] { "src/**" }, version = yours });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(current, body.GetProperty("version").GetInt32());
        Assert.Equal($"version {current} vs yours {yours}", body.GetProperty("reason").GetString());
        var task = new LocalTaskService(ui.Workspace, "demo").Get(2)!;
        Assert.Equal("Someone else", task.Title);
        Assert.Empty(PoolTaskHints.PathsFrom(task.Body));
        Assert.Equal(current, new LocalTaskService(ui.Workspace, "demo").Version(2));
    }

    [Fact]
    public async Task A_matching_version_saves_and_the_response_carries_the_new_version()
    {
        await using var ui = await WithTasksAsync();
        var (_, loaded) = await ui.GetAsync(Tasks + "/2");
        var yours = loaded.GetProperty("version").GetInt32();

        var (status, saved) = await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { title = "Mine", version = yours });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Mine", new LocalTaskService(ui.Workspace, "demo").Get(2)!.Title);
        Assert.True(saved.GetProperty("version").GetInt32() > yours);
    }

    [Fact]
    public async Task The_old_request_with_title_body_and_labels_and_no_version_still_works()
    {
        await using var ui = await WithTasksAsync();
        var (status, view) = await ui.SendAsync(HttpMethod.Put, Tasks + "/2", new { title = "Old shape", body = "Body 2", labels = new[] { "z" } });

        Assert.Equal(HttpStatusCode.OK, status);
        var task = new LocalTaskService(ui.Workspace, "demo").Get(2)!;
        Assert.Equal("Old shape", task.Title);
        Assert.Equal("Body 2", task.Body);
        Assert.Equal(["z"], task.Labels);
        Assert.False(task.Closed);
        Assert.Null(task.ParentNumber);
        Assert.Equal("Old shape", view.GetProperty("task").GetProperty("title").GetString());
    }
}
