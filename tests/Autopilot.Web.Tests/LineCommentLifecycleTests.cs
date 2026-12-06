using System.Net;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Task 213, slice 4: edit and delete until a comment is sent into a rework run, and the state the section reads.</summary>
public sealed class LineCommentLifecycleTests
{
    private sealed class FakeMirror : ILineThreadMirror
    {
        public int Posts { get; private set; }

        public bool Handles(AutopilotConfig config) => true;

        public Task PostAsync(AutopilotConfig config, string repositoryFolder, int pullRequestId, LineComment comment, CancellationToken ct)
        {
            Posts++;
            return Task.CompletedTask;
        }
    }

    private const string Pr = "Draft pull request: https://dev.azure.com/o/p/_git/r/pullrequest/22";

    private static async Task<(UiFixture Ui, long RunId, string CommentId, FakeMirror? Mirror)> WithCommentAsync(bool mirrored)
    {
        var ui = new UiFixture();
        FakeMirror? mirror = null;
        if (mirrored)
        {
            mirror = new FakeMirror();
            ui.Options.LineMirror = mirror;
        }

        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("5", ImplementOutcome.Rejected, mirrored ? Pr : "no", "autopilot/5", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        var (_, saved) = await ui.PostAsync($"/api/projects/demo/runs/{run.Id}/line-comments", new { file = "src/A.cs", side = "new", line = 2, text = "Use a constant." });
        return (ui, run.Id, saved.GetProperty("id").GetString()!, mirror);
    }

    [Fact]
    public async Task An_edit_changes_the_text_and_is_not_posted_to_the_pull_request_again()
    {
        var (ui, _, id, mirror) = await WithCommentAsync(mirrored: true);
        await using var owned = ui;

        var (status, edited) = await ui.SendAsync(HttpMethod.Put, $"/api/projects/demo/line-comments/{id}", new { text = "  Use a named constant.  " });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Use a named constant.", edited.GetProperty("text").GetString());
        Assert.Equal("sent", edited.GetProperty("mirrorStatus").GetString());
        Assert.Equal(1, mirror!.Posts);
        Assert.Equal("Use a named constant.", new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Get(id)!.Text);
    }

    [Fact]
    public async Task An_empty_edit_and_an_unknown_comment_are_refused()
    {
        var (ui, _, id, _) = await WithCommentAsync(mirrored: false);
        await using var owned = ui;

        var (empty, _) = await ui.SendAsync(HttpMethod.Put, $"/api/projects/demo/line-comments/{id}", new { text = "   " });
        var (unknown, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/line-comments/nope", new { text = "x" });
        var (gone, _) = await ui.SendAsync(HttpMethod.Delete, "/api/projects/demo/line-comments/nope");

        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal(HttpStatusCode.NotFound, gone);
        Assert.Equal("Use a constant.", new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Get(id)!.Text);
    }

    [Fact]
    public async Task A_delete_removes_only_the_local_copy()
    {
        var (ui, _, id, mirror) = await WithCommentAsync(mirrored: true);
        await using var owned = ui;

        var (status, _) = await ui.SendAsync(HttpMethod.Delete, $"/api/projects/demo/line-comments/{id}");

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Null(new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Get(id));
        Assert.Equal(1, mirror!.Posts);
    }

    [Fact]
    public async Task A_comment_sent_into_a_rework_run_can_no_longer_be_edited_or_deleted()
    {
        var (ui, _, id, _) = await WithCommentAsync(mirrored: false);
        await using var owned = ui;
        var (started, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = true, commentIds = new[] { id } });
        Assert.Equal(HttpStatusCode.Accepted, started);

        var (edit, _) = await ui.SendAsync(HttpMethod.Put, $"/api/projects/demo/line-comments/{id}", new { text = "changed" });
        var (delete, _) = await ui.SendAsync(HttpMethod.Delete, $"/api/projects/demo/line-comments/{id}");

        Assert.Equal(HttpStatusCode.Conflict, edit);
        Assert.Equal(HttpStatusCode.Conflict, delete);
        var kept = new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Get(id)!;
        Assert.Equal("Use a constant.", kept.Text);
        Assert.NotNull(kept.ReworkJobId);
    }

    [Fact]
    public async Task The_state_says_whether_comments_are_mirrored_and_whether_a_run_of_the_task_is_active()
    {
        var (ui, runId, id, _) = await WithCommentAsync(mirrored: true);
        await using var owned = ui;

        var (_, idle) = await ui.GetAsync($"/api/projects/demo/tasks/5/rework-state?runId={runId}");
        Assert.True(idle.GetProperty("mirror").GetProperty("enabled").GetBoolean());
        Assert.Equal(22, idle.GetProperty("mirror").GetProperty("pullRequestId").GetInt32());
        Assert.False(idle.GetProperty("busy").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, idle.GetProperty("active").ValueKind);
        Assert.Equal(id, idle.GetProperty("comments")[0].GetProperty("id").GetString());

        var job = new Autopilot.Core.Jobs.JobService(ui.Workspace, "demo").Create("5");
        var (_, busy) = await ui.GetAsync($"/api/projects/demo/tasks/5/rework-state?runId={runId}");
        Assert.True(busy.GetProperty("busy").GetBoolean());
        Assert.Equal(job.Id, busy.GetProperty("active").GetProperty("jobId").GetString());
    }

    [Fact]
    public async Task The_state_of_a_run_without_a_pull_request_or_a_mirror_is_local_only()
    {
        var (ui, runId, _, _) = await WithCommentAsync(mirrored: false);
        await using var owned = ui;

        var (status, state) = await ui.GetAsync($"/api/projects/demo/tasks/5/rework-state?runId={runId}");
        var (missing, _) = await ui.GetAsync("/api/projects/demo/tasks/5/rework-state?runId=999");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(state.GetProperty("mirror").GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, missing);
    }
}
