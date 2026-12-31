using Autopilot.Core.Pool;
using Autopilot.Core.Updates;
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
        Assert.Equal(ui.Workspace.Root, ui.Launcher.Launched[0].Folder);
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
        Assert.Equal(ui.RepoFolder, started.Folder);   // the person's own script starts in the project folder (ADR 0293)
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

    [Theory]
    [InlineData("carried")]
    [InlineData("passed")]
    [InlineData("other pid")]
    [InlineData("none")]
    public async Task The_watchdog_restarts_the_recorded_run_with_its_options_unless_its_stop_time_passed(string kind)
    {
        var now = DateTimeOffset.UtcNow;
        await using var ui = new UiFixture(clock: TestClock.At(now.AddMinutes(10)));
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task 1" });
        await ui.PostAsync(Pool, new { id = "1" });
        var zone = ui.Options.Clock.LocalTimeZone;
        string At(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, zone).ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture);
        // The run beat until after its stop time (a task was still finishing), then died: the stop time lies before the last heartbeat.
        var deadline = kind == "passed" ? now.AddMinutes(-20) : now.AddMinutes(90);
        var until = At(deadline);
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Beat(31337, now);
        if (kind != "none")
        {
            // Started attended (as a run from the site is): the restart still passes --unattended. A command of a pid without a heartbeat row is not the dead run's: the plain restart.
            PoolRunCommandStore.Save(ui.Workspace, "demo", new PoolRunCommand(kind == "other pid" ? 4242 : 31337, "/opt/ap",
                ["pool", "run", "--project", "demo", "--limit", "3", "--until", until, "--integration-branch", "int/x", "--release", "v2"], "/repo", Deadline: deadline));
        }

        var started = new PoolWatchdogWatcher(ui.Options, new ProjectScopes(ui.Options)).Check();

        switch (kind)
        {
            case "carried":
                Assert.Equal(["demo"], started);
                var run = Assert.Single(ui.Launcher.Launched);
                Assert.Equal("/opt/ap", run.File);
                Assert.Equal(ui.Workspace.Root, run.Folder);   // also for a run that was recorded with another folder
                var args = run.Arguments.ToList();
                Assert.Contains("--unattended", args);
                Assert.Equal("3", args[args.IndexOf("--limit") + 1]);
                Assert.Equal(until, args[args.IndexOf("--until") + 1]);
                Assert.Equal("int/x", args[args.IndexOf("--integration-branch") + 1]);
                Assert.Equal("v2", args[args.IndexOf("--release") + 1]);
                // The recorded absolute stop time goes with it, so a slow start cannot move it to the next day.
                Assert.Equal(deadline, DateTimeOffset.Parse(args[args.IndexOf("--until-at") + 1], System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal("restarted by watchdog", args[args.IndexOf("--started-by") + 1]);
                break;
            case "passed":
                Assert.Empty(started);
                Assert.Empty(ui.Launcher.Launched);
                Assert.Contains("of the dead run has passed", File.ReadAllText(state.PoolLogPath));
                break;
            default:
                Assert.Equal(["demo"], started);
                var plain = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
                Assert.Equal(ui.Workspace.Root, ui.Launcher.Launched[0].Folder);
                Assert.Contains("--unattended", plain);
                Assert.DoesNotContain("--limit", plain);
                Assert.Equal("restarted by watchdog", plain[plain.IndexOf("--started-by") + 1]);
                break;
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
