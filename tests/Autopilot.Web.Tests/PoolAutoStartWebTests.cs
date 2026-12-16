using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>ADR 0204: a person who puts a task into the pool starts a run when none is alive (Autopilot mode); a fake launcher stands for the process.</summary>
public sealed class PoolAutoStartWebTests
{
    private const string Pool = "/api/projects/demo/pool";

    private static async Task<UiFixture> ProjectAsync(bool autopilotMode)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task 1" });
        if (autopilotMode)
        {
            new WorkspaceSettings(ui.Workspace).SetAutopilotMode(true);
        }

        return ui;
    }

    [Fact]
    public async Task Adding_a_task_in_autopilot_mode_starts_one_unattended_run_that_says_why()
    {
        await using var ui = await ProjectAsync(autopilotMode: true);

        await ui.PostAsync(Pool, new { id = "1" });
        await ui.PostAsync(Pool, new { id = "1" });   // already in the pool: no second start

        var args = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
        Assert.Equal(["pool", "run"], args.Skip(args.IndexOf("pool")).Take(2));
        Assert.Contains("--unattended", args);
        Assert.Equal("auto-start after task 1 was queued", args[args.IndexOf("--started-by") + 1]);
    }

    [Fact]
    public async Task Without_autopilot_mode_adding_a_task_starts_nothing()
    {
        await using var ui = await ProjectAsync(autopilotMode: false);

        await ui.PostAsync(Pool, new { id = "1" });

        Assert.Empty(ui.Launcher.Launched);
    }
}
