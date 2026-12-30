using Autopilot.Core;
using Autopilot.Core.Process;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Task 697: doctor finds scheduled jobs that start an older Autopilot, and a scheduled run that cannot start leaves a marker.</summary>
public sealed class ScheduledProgramCliTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeReadingScheduler _scheduler = new();
    private (string File, IReadOnlyList<string> Arguments) _program = ("oldcopy", []);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    internal sealed class FakeReadingScheduler : IScheduler, IJobCommandReader, IJobHealthReader
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        /// <summary>The last result Task Scheduler would report; the working directory is the one the job was installed with.</summary>
        public int? LastResult { get; set; }

        public bool DropWorkingDirectory { get; set; }

        public Task<JobHealth?> HealthOfAsync(string jobName, CancellationToken ct) =>
            Task.FromResult(Jobs.TryGetValue(jobName, out var job) ? new JobHealth(DropWorkingDirectory ? null : job.WorkingDirectory, LastResult) : null);

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.Remove(name));

        /// <summary>When set, reading the scheduler fails with this message, as an unreadable crontab does.</summary>
        public string? ReadFails { get; set; }

        public Task<bool> ExistsAsync(string name, CancellationToken ct) =>
            ReadFails is null ? Task.FromResult(Jobs.ContainsKey(name)) : throw new Autopilot.Core.Workspace.WorkspaceException(ReadFails);

        public Task<string?> CommandOfAsync(string jobName, CancellationToken ct) => Task.FromResult(Jobs.TryGetValue(jobName, out var job) ? job.Command : null);
    }

    private static Task<ProcessResult> Versions(string exe, CancellationToken ct) =>
        Task.FromResult(new ProcessResult(exe == "oldcopy" ? 0 : 1, exe == "oldcopy" ? "0.1.0\n" : string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            Scheduler = _scheduler,
            Program = _program,
            ProgramVersionRun = Versions,
            FileExists = _ => true,
            ClaudeTasksFolder = _temp.Combine("claude-tasks"),
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> AddScheduledProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        Assert.Equal(0, (await RunAsync("schedule", "add", "--id", "hello", "--name", "Hello", "--at", "23:59", "--prompt", "Say hello.", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("schedule", "on", "hello", "--project", "demo")).Exit);
        return repo;
    }

    [Fact]
    public async Task Doctor_fails_the_job_that_starts_an_older_copy_and_names_the_fix()
    {
        using var repo = await AddScheduledProjectAsync();

        var doctor = await RunAsync("doctor", "--skip-build", "--project", "demo");

        Assert.Contains("scheduled job", doctor.Out);
        Assert.Contains("Autopilot demo schedule hello", doctor.Out);
        Assert.Contains("0.1.0", doctor.Out);
        Assert.Contains("autopilot schedule on hello --project demo", doctor.Out);
        Assert.NotEqual(0, doctor.Exit);
    }

    [Fact]
    public async Task Doctor_warns_about_a_job_without_a_working_directory_and_about_an_error_result_with_no_recorded_run()
    {
        using var repo = await AddScheduledProjectAsync();

        // Installed from the CLI: the job carries the workspace folder and its last start is fine.
        Assert.Equal(_temp.Combine("ws"), _scheduler.Jobs["Autopilot demo schedule hello"].WorkingDirectory);
        var healthy = await RunAsync("doctor", "--skip-build", "--project", "demo");
        Assert.DoesNotContain("no working directory", healthy.Out);
        Assert.DoesNotContain("error code", healthy.Out);

        _scheduler.DropWorkingDirectory = true;
        _scheduler.LastResult = -2147024894;
        var doctor = await RunAsync("doctor", "--skip-build", "--project", "demo");

        Assert.Contains("it has no working directory", doctor.Out);
        Assert.Contains("0x80070002", doctor.Out);
        Assert.Contains("no run was recorded", doctor.Out);
    }

    [Fact]
    public async Task Doctor_warns_about_stored_schedules_without_a_job_and_reinstall_lists_then_installs_only_those_that_are_on()
    {
        using var repo = await AddScheduledProjectAsync();
        Assert.Equal(0, (await RunAsync("schedule", "add", "--id", "cold", "--name", "Cold", "--at", "22:00", "--prompt", "Stay off.", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("schedule", "set", "--at", "02:30", "--yes", "--project", "demo")).Exit);

        // Every stored schedule has its job: no such warning.
        Assert.DoesNotContain("schedule not installed", (await RunAsync("doctor", "--skip-build", "--project", "demo")).Out);

        // The workspace moved to another computer: the scheduler is empty.
        _scheduler.Jobs.Clear();
        var doctor = await RunAsync("doctor", "--skip-build", "--project", "demo");
        Assert.Contains("the night schedule of project demo", doctor.Out);
        Assert.Contains("prompt schedule 'hello' of project demo", doctor.Out);
        Assert.DoesNotContain("'cold'", doctor.Out);
        Assert.Contains("autopilot schedule reinstall --project demo --yes", doctor.Out);

        _program = ("newcopy", []);
        var listed = await RunAsync("schedule", "reinstall", "--project", "demo");
        Assert.Contains("the night schedule of project demo: NOT installed", listed.Out);
        Assert.Contains("prompt schedule 'hello' of project demo: NOT installed", listed.Out);
        Assert.DoesNotContain("cold", listed.Out);
        Assert.Contains("Add --yes", listed.Out);
        Assert.Empty(_scheduler.Jobs);

        var installed = await RunAsync("schedule", "reinstall", "--project", "demo", "--yes");
        Assert.Equal(0, installed.Exit);
        Assert.StartsWith("newcopy ", _scheduler.Jobs["autopilot-demo"].Command);
        Assert.Contains(" pool run", _scheduler.Jobs["autopilot-demo"].Command);
        Assert.StartsWith("newcopy ", _scheduler.Jobs["Autopilot demo schedule hello"].Command);
        Assert.DoesNotContain("Autopilot demo schedule cold", _scheduler.Jobs.Keys);
        Assert.DoesNotContain("schedule not installed", (await RunAsync("doctor", "--skip-build", "--project", "demo")).Out);

        // An unreadable scheduler is unknown, not missing: schedule show says so and succeeds, doctor warns.
        _scheduler.ReadFails = "crontab -l failed: permission denied";
        var shown = await RunAsync("schedule", "show", "--project", "demo");
        Assert.Equal(0, shown.Exit);
        Assert.Contains("Installed: unknown", shown.Out);
        Assert.Contains("permission denied", shown.Out);
        var unknown = await RunAsync("doctor", "--skip-build", "--project", "demo");
        Assert.Contains("schedule state unknown", unknown.Out);
        Assert.Contains("permission denied", unknown.Out);
        Assert.DoesNotContain("schedule not installed", unknown.Out);
    }

    [Fact]
    public async Task Doctor_says_nothing_about_jobs_of_a_workspace_without_schedules()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);

        var doctor = await RunAsync("doctor", "--skip-build", "--project", "demo");

        Assert.DoesNotContain("scheduled job", doctor.Out);
    }

    [Fact]
    public async Task A_scheduled_run_that_cannot_open_its_project_leaves_a_marker_that_doctor_shows()
    {
        using var repo = await AddScheduledProjectAsync();
        var ws = _temp.Combine("ws");

        // The registered project is not found under this key: the run fails before it can record anything.
        Assert.NotEqual(0, (await RunAsync("schedule", "run", "hello", "--scheduled", "--project", "elsewhere")).Exit);

        var marker = ScheduleFailureMarkers.Read(ws, "elsewhere", "hello");
        Assert.NotNull(marker);
        Assert.False(string.IsNullOrWhiteSpace(marker!.Message));

        // A project with a marker is shown by doctor of that project.
        ScheduleFailureMarkers.Write(ws, "demo", "hello", marker);
        var doctor = await RunAsync("doctor", "--skip-build", "--project", "demo");
        Assert.Contains("scheduled run", doctor.Out);
        Assert.Contains("schedule hello of project demo could not start", doctor.Out);
    }

    [Fact]
    public async Task The_night_jobs_that_cannot_open_the_workspace_leave_their_own_failure_file_and_doctor_shows_it()
    {
        using var repo = await AddScheduledProjectAsync();
        var ws = _temp.Combine("ws");

        Assert.NotEqual(0, (await RunAsync("pool", "run", "--scheduled", "--project", "elsewhere")).Exit);
        Assert.NotEqual(0, (await RunAsync("pool", "run", "--resume-limit", "--project", "elsewhere")).Exit);
        Assert.NotEqual(0, (await RunAsync("schedule", "catch-up", "--project", "elsewhere")).Exit);
        Assert.NotEqual(0, (await RunAsync("kb", "keeper", "--trigger", "daily", "--project", "elsewhere")).Exit);
        // A person's own run leaves nothing behind.
        Assert.NotEqual(0, (await RunAsync("pool", "run", "--project", "other")).Exit);

        Assert.Equal(["_catch-up", "_keeper", "_pool", "_resume"], ScheduleFailureMarkers.ReadAll(ws, "elsewhere").Keys);
        Assert.Empty(ScheduleFailureMarkers.ReadAll(ws, "other"));
        var pool = ScheduleFailureMarkers.Read(ws, "elsewhere", ScheduleFailureMarkers.PoolJob)!;
        Assert.False(string.IsNullOrWhiteSpace(pool.Message));
        Assert.False(string.IsNullOrWhiteSpace(pool.Version));

        ScheduleFailureMarkers.Write(ws, "demo", ScheduleFailureMarkers.PoolJob, pool);
        var doctor = await RunAsync("doctor", "--skip-build", "--project", "demo");
        Assert.Contains("night pool run of project demo could not start", doctor.Out);

        // The next run of the job that opens the workspace deletes its file.
        ScheduleFailureMarkers.Write(ws, "demo", ScheduleFailureMarkers.CatchUpJob, pool);
        await RunAsync("schedule", "catch-up", "--project", "demo");
        Assert.Null(ScheduleFailureMarkers.Read(ws, "demo", ScheduleFailureMarkers.CatchUpJob));
        Assert.NotNull(ScheduleFailureMarkers.Read(ws, "demo", ScheduleFailureMarkers.PoolJob));

        // A pool run --scheduled that opens the workspace (empty queue) deletes its own file.
        await RunAsync("pool", "run", "--scheduled", "--project", "demo");
        Assert.Null(ScheduleFailureMarkers.Read(ws, "demo", ScheduleFailureMarkers.PoolJob));
    }

    [Fact]
    public async Task A_scheduled_start_leaves_a_pool_held_for_its_start_script_alone()
    {
        using var repo = await AddScheduledProjectAsync();
        var state = new Autopilot.Core.Pool.PoolStateStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");
        state.HoldStart("the start script x does not exist", DateTimeOffset.UtcNow);

        var run = await RunAsync("pool", "run", "--scheduled", "--project", "demo");

        Assert.Equal(0, run.Exit);
        Assert.Contains("does nothing", run.Out);
        Assert.Contains("does nothing", File.ReadAllText(state.PoolLogPath));
        Assert.True(Autopilot.Core.Pool.PoolStateStore.IsHeldStart(state.CurrentPause()));
    }

    [Fact]
    public async Task A_later_scheduled_run_that_gets_going_clears_the_marker()
    {
        using var repo = await AddScheduledProjectAsync();
        var ws = _temp.Combine("ws");
        ScheduleFailureMarkers.Write(ws, "demo", "hello", new ScheduleFailure(DateTimeOffset.UtcNow, "1.0.0", "older than the workspace database"));

        // Whatever the run itself ends in (no agent here), it got past opening the workspace.
        try
        {
            await RunAsync("schedule", "run", "hello", "--scheduled", "--project", "demo");
        }
        catch (Exception)
        {
            // The run has no agent to talk to in this test.
        }

        Assert.Null(ScheduleFailureMarkers.Read(ws, "demo", "hello"));
    }
}
