using System.Net;
using Autopilot.Core;
using Autopilot.Core.Diff;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Task 213, slice 3: Confirm turns the saved comments into one rework run; nothing starts before it.</summary>
public sealed class LineCommentReworkTests
{
    private static async Task<(UiFixture Ui, string[] Ids)> WithCommentsAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("5", ImplementOutcome.Rejected, "no", "autopilot/5", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        var ids = new List<string>();
        foreach (var (file, line, text) in new[] { ("src/A.cs", 2, "Use a constant."), ("src/B.cs", 7, "Rename this.") })
        {
            var (_, saved) = await ui.PostAsync($"/api/projects/demo/runs/{run.Id}/line-comments", new { file, side = "new", line, text });
            ids.Add(saved.GetProperty("id").GetString()!);
        }

        return (ui, [.. ids]);
    }

    [Fact]
    public async Task Saving_comments_starts_no_run_and_a_rework_without_confirm_data_is_refused()
    {
        var (ui, ids) = await WithCommentsAsync();
        await using var owned = ui;

        Assert.Empty(ui.Launcher.Launched);

        var (noConfirm, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { commentIds = ids });
        var (noIds, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = true, commentIds = Array.Empty<string>() });
        var (falseConfirm, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = false, commentIds = ids });

        Assert.Equal(HttpStatusCode.BadRequest, noConfirm);
        Assert.Equal(HttpStatusCode.BadRequest, noIds);
        Assert.Equal(HttpStatusCode.BadRequest, falseConfirm);
        Assert.Empty(ui.Launcher.Launched);
        Assert.Equal(2, new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Pending("5").Count);
    }

    [Fact]
    public async Task Confirm_starts_one_run_whose_instruction_has_each_comments_file_line_and_text()
    {
        var (ui, ids) = await WithCommentsAsync();
        await using var owned = ui;

        var (status, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = true, commentIds = ids });

        Assert.Equal(HttpStatusCode.Accepted, status);
        var launched = Assert.Single(ui.Launcher.Launched);
        var args = launched.Arguments.ToList();
        Assert.Equal("implement", args[args.IndexOf("5") - 1]);
        var file = args[args.IndexOf("--rework-file") + 1];
        var text = File.ReadAllText(file);
        Assert.Contains("src/A.cs:2", text);
        Assert.Contains("Use a constant.", text);
        Assert.Contains("src/B.cs:7", text);
        Assert.Contains("Rename this.", text);

        // The comments are now locked to the job that took them.
        var all = new LineCommentStore(ui.Workspace.ProjectFolder("demo")).ForTask("5");
        Assert.All(all, c => Assert.NotNull(c.ReworkJobId));
        Assert.Empty(new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Pending("5"));
    }

    [Fact]
    public async Task A_second_confirm_for_the_same_comments_is_refused_with_409_and_starts_nothing()
    {
        var (ui, ids) = await WithCommentsAsync();
        await using var owned = ui;

        await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = true, commentIds = ids });
        var (again, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = true, commentIds = ids });

        Assert.Equal(HttpStatusCode.Conflict, again);
        Assert.Single(ui.Launcher.Launched);
    }

    [Fact]
    public async Task A_rework_is_refused_with_409_while_a_run_of_the_task_is_active()
    {
        var (ui, ids) = await WithCommentsAsync();
        await using var owned = ui;
        new Autopilot.Core.Jobs.JobService(ui.Workspace, "demo").Create("5");

        var (status, _) = await ui.PostAsync("/api/projects/demo/tasks/5/rework", new { confirm = true, commentIds = ids });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Empty(ui.Launcher.Launched);
        Assert.Equal(2, new LineCommentStore(ui.Workspace.ProjectFolder("demo")).Pending("5").Count);
    }

    [Fact]
    public void The_instruction_prefixes_every_comment_with_file_and_line_and_keeps_text_as_data()
    {
        var now = DateTimeOffset.UtcNow;
        var text = LineCommentStore.Instruction(
        [
            new LineComment("1", "5", 1, "src/A.cs", "new", 2, "line one\nline two; rm -rf /", "me", now),
            new LineComment("2", "5", 1, "src/B.cs", "old", 9, "<b>x</b>", "me", now),
        ]);

        Assert.Contains("- src/A.cs:2 (new side) line one line two; rm -rf /", text);
        Assert.Contains("- src/B.cs:9 (old side) <b>x</b>", text);
    }
}
