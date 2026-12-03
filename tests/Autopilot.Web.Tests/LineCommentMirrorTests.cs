using System.Net;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Task 213, slice 2: a saved line comment is mirrored to the pull request thread, for Azure DevOps only.</summary>
public sealed class LineCommentMirrorTests
{
    private sealed class FakeMirror(bool handles, Exception? failure = null) : ILineThreadMirror
    {
        public List<(int Pr, LineComment Comment)> Posted { get; } = [];

        public Exception? Failure { get; set; } = failure;

        public bool Handles(AutopilotConfig config) => handles;

        public Task PostAsync(AutopilotConfig config, string repositoryFolder, int pullRequestId, LineComment comment, CancellationToken ct)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Posted.Add((pullRequestId, comment));
            return Task.CompletedTask;
        }
    }

    private static async Task<(UiFixture Ui, long RunId)> WithRunAsync(ILineThreadMirror mirror, string message)
    {
        var ui = new UiFixture();
        ui.Options.LineMirror = mirror;
        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("5", ImplementOutcome.Rejected, message, "autopilot/5", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        return (ui, run.Id);
    }

    private const string Pr = "Draft pull request: https://dev.azure.com/o/p/_git/r/pullrequest/22";

    private static object Body(string text = "Use a constant.") => new { file = "src/A.cs", side = "new", line = 2, text };

    [Fact]
    public async Task Saving_a_comment_posts_one_thread_for_the_runs_pull_request_and_marks_it_sent()
    {
        var mirror = new FakeMirror(handles: true);
        var (ui, runId) = await WithRunAsync(mirror, Pr);
        await using var owned = ui;

        var (status, saved) = await ui.PostAsync($"/api/projects/demo/runs/{runId}/line-comments", Body());

        Assert.Equal(HttpStatusCode.Created, status);
        var (pr, posted) = Assert.Single(mirror.Posted);
        Assert.Equal(22, pr);
        Assert.Equal(("src/A.cs", 2, "new"), (posted.File, posted.Line, posted.Side));
        Assert.Equal(saved.GetProperty("id").GetString(), posted.Id);
        Assert.Equal("sent", saved.GetProperty("mirrorStatus").GetString());
        Assert.Equal(22, saved.GetProperty("pullRequestId").GetInt32());
    }

    [Fact]
    public async Task A_failed_mirror_keeps_the_comment_with_the_reason_and_send_again_retries_it()
    {
        var mirror = new FakeMirror(handles: true, failure: new InvalidOperationException("401 from Azure DevOps"));
        var (ui, runId) = await WithRunAsync(mirror, Pr);
        await using var owned = ui;

        var (status, saved) = await ui.PostAsync($"/api/projects/demo/runs/{runId}/line-comments", Body());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("failed", saved.GetProperty("mirrorStatus").GetString());
        Assert.Contains("401", saved.GetProperty("mirrorError").GetString());
        Assert.Single(new LineCommentStore(ui.Workspace.ProjectFolder("demo")).ForTask("5"));

        mirror.Failure = null;
        var (retryStatus, retried) = await ui.PostAsync($"/api/projects/demo/line-comments/{saved.GetProperty("id").GetString()}/mirror", new { });

        Assert.Equal(HttpStatusCode.OK, retryStatus);
        Assert.Equal("sent", retried.GetProperty("mirrorStatus").GetString());
        Assert.Single(mirror.Posted);
    }

    [Fact]
    public async Task A_tracker_that_is_not_azure_devops_gets_no_mirror_and_the_comment_stays_local()
    {
        var mirror = new FakeMirror(handles: false);
        var (ui, runId) = await WithRunAsync(mirror, Pr);
        await using var owned = ui;

        var (status, saved) = await ui.PostAsync($"/api/projects/demo/runs/{runId}/line-comments", Body());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Empty(mirror.Posted);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, saved.GetProperty("mirrorStatus").ValueKind);
    }

    [Fact]
    public async Task A_run_without_a_pull_request_is_not_mirrored()
    {
        var mirror = new FakeMirror(handles: true);
        var (ui, runId) = await WithRunAsync(mirror, "no pull request here");
        await using var owned = ui;

        var (status, _) = await ui.PostAsync($"/api/projects/demo/runs/{runId}/line-comments", Body());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Empty(mirror.Posted);
    }
}
