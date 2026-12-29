using Autopilot.Core.Pool;
using Autopilot.TestSupport;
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

    private static string WriteStartScript(UiFixture ui)
    {
        var folder = ui.Workspace.ProjectFolder("demo");
        var name = OperatingSystem.IsWindows() ? "start-pool.cmd" : "start-pool.sh";
        File.WriteAllText(Path.Combine(folder, "autopilot.json"), $"{{ \"pool\": {{ \"startCommand\": \"{name}\" }} }}");
        var script = Path.Combine(folder, name);
        File.WriteAllText(script, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return script;
    }

    [Fact]
    public async Task With_a_start_script_the_auto_start_starts_the_script()
    {
        await using var ui = await ProjectAsync(autopilotMode: true);
        var script = WriteStartScript(ui);

        await ui.PostAsync(Pool, new { id = "1" });

        var started = Assert.Single(ui.Launcher.Launched);
        Assert.Equal(script, started.File);
        Assert.Empty(started.Arguments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_watchdog_starts_the_checked_start_script_or_nothing(bool scriptThere)
    {
        var now = DateTimeOffset.UtcNow;
        // Ten minutes ahead, so the machine is older than the last heartbeat on a computer that has just started too.
        await using var ui = new UiFixture(clock: TestClock.At(now.AddMinutes(10)));
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task 1" });
        await ui.PostAsync(Pool, new { id = "1" });
        var script = WriteStartScript(ui);
        if (!scriptThere)
        {
            File.Delete(script);
        }

        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Beat(31337, now);

        var started = new PoolWatchdogWatcher(ui.Options, new ProjectScopes(ui.Options)).Check();

        if (scriptThere)
        {
            Assert.Equal(["demo"], started);
            Assert.Equal(script, Assert.Single(ui.Launcher.Launched).File);
        }
        else
        {
            Assert.Empty(started);
            Assert.Empty(ui.Launcher.Launched);
            Assert.True(PoolStateStore.IsHeldStart(state.CurrentPause()));
        }
    }

    [Fact]
    public async Task Without_autopilot_mode_adding_a_task_starts_nothing()
    {
        await using var ui = await ProjectAsync(autopilotMode: false);

        await ui.PostAsync(Pool, new { id = "1" });

        Assert.Empty(ui.Launcher.Launched);
    }
}
