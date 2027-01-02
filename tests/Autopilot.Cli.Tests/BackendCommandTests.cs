using System.Text.Json;
using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>The new commands against a temp workspace, with a fake scheduler, launcher and killer. Never claude, never the OS scheduler.</summary>
public sealed class BackendCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeScheduler _scheduler = new();
    private readonly FakeLauncher _launcher = new();
    private readonly FakeKiller _killer = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            Scheduler = _scheduler,
            JobLauncher = _launcher,
            ProcessKiller = _killer,
            IsProcessAlive = _ => true,
            JoinPollInterval = TimeSpan.FromMilliseconds(20),
            Program = ("autopilot", []),
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> AddProjectAsync(string key = "demo")
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", key, "--repo", repo.Root)).Exit);
        return repo;
    }

    [Fact]
    public async Task Pool_commands_keep_the_queue_in_the_database()
    {
        using var repo = await AddProjectAsync();

        Assert.Contains("Added 1.", (await RunAsync("pool", "add", "1", "2", "3", "--project", "demo")).Out);
        Assert.Contains("already in the pool", (await RunAsync("pool", "add", "2", "--project", "demo")).Out);
        Assert.Equal(0, (await RunAsync("pool", "remove", "3", "--project", "demo")).Exit);
        var state = new Autopilot.Core.Pool.PoolStateStore(new Autopilot.Core.Workspace.Workspace(WorkspacePath), "demo");
        state.Park("3", null, "old reason", DateTimeOffset.UtcNow);
        Assert.Contains(state.Parked(), p => p.WorkItemId == "3");
        Assert.Contains("Added 3.", (await RunAsync("pool", "add", "3", "--project", "demo")).Out);
        Assert.DoesNotContain(state.Parked(), p => p.WorkItemId == "3");
        Assert.Equal(0, (await RunAsync("pool", "move", "3", "1", "--project", "demo")).Exit);
        using var json = JsonDocument.Parse((await RunAsync("pool", "list", "--json", "--project", "demo")).Out);
        Assert.Equal(["3", "1", "2"], json.RootElement.EnumerateArray().Select(e => e.GetProperty("workItemId").GetString()));
        Assert.Equal(0, (await RunAsync("pool", "remove", "1", "--project", "demo")).Exit);
        Assert.Equal(1, (await RunAsync("pool", "remove", "1", "--project", "demo")).Exit);
        Assert.Contains("Removed 2", (await RunAsync("pool", "clear", "--project", "demo")).Out);
        Assert.Contains("empty", (await RunAsync("pool", "list", "--project", "demo")).Out);
        Assert.False(File.Exists(Path.Combine(repo.Root, ".autopilot", "out", "pool.json")));
    }

    [Fact]
    public async Task Pool_add_starts_a_run_under_the_conditions_of_adr_0204_and_says_why_none_started()
    {
        using var repo = await AddProjectAsync();

        var off = await RunAsync("pool", "add", "1", "--project", "demo");
        Assert.Contains("No pool run started: Autopilot mode is off.", off.Out, StringComparison.Ordinal);
        Assert.Empty(_launcher.Launched);

        new Autopilot.Core.Workspace.WorkspaceSettings(new Autopilot.Core.Workspace.Workspace(WorkspacePath)).SetAutopilotMode(true);
        var on = await RunAsync("pool", "add", "2", "--project", "demo");
        Assert.Contains("Started a pool run (process 9001)", on.Out, StringComparison.Ordinal);
        Assert.Contains("pool", Assert.Single(_launcher.Launched).Args);

        var again = await RunAsync("pool", "add", "2", "--project", "demo");
        Assert.DoesNotContain("Started a pool run", again.Out, StringComparison.Ordinal);
        Assert.Single(_launcher.Launched);
    }

    [Fact]
    public async Task Pool_status_says_no_run_is_alive_while_a_task_waits_in_the_pool_and_stays_silent_when_it_is_empty()
    {
        using var repo = await AddProjectAsync();

        Assert.DoesNotContain("No pool run is alive", (await RunAsync("pool", "status", "--project", "demo")).Out);

        Assert.Equal(0, (await RunAsync("pool", "add", "1", "--project", "demo")).Exit);
        var text = (await RunAsync("pool", "status", "--project", "demo")).Out;
        Assert.Contains("No pool run is alive; 1 task waits in the pool since ", text, StringComparison.Ordinal);
        using var json = JsonDocument.Parse((await RunAsync("pool", "status", "--json", "--project", "demo")).Out);
        Assert.Contains("1 task waits", json.RootElement.GetProperty("run").GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_list_shows_started_tasks_first_and_marks_them()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("pool", "add", "1", "2", "3", "--project", "demo")).Exit);
        new Autopilot.Core.Pool.PoolStateStore(new Autopilot.Core.Workspace.Workspace(WorkspacePath), "demo").CountAgentRun("3", "implement", DateTimeOffset.UtcNow);

        using var json = JsonDocument.Parse((await RunAsync("pool", "list", "--json", "--project", "demo")).Out);
        Assert.Equal(["3", "1", "2"], json.RootElement.EnumerateArray().Select(e => e.GetProperty("workItemId").GetString()));
        Assert.True(json.RootElement[0].GetProperty("started").GetBoolean());
        Assert.False(json.RootElement[1].GetProperty("started").GetBoolean());
        var text = (await RunAsync("pool", "list", "--project", "demo")).Out;
        Assert.Contains("  3. 3  (started: runs first)", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf(". 3", StringComparison.Ordinal) < text.IndexOf(". 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pool_add_and_move_with_require_label_change_nothing_for_a_task_without_the_label()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Fix the merge abort", "--label", "process-improvement", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "A plain task", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "Another process task", "--label", "process-improvement", "--project", "demo")).Exit);

        var refusedAdd = await RunAsync("pool", "add", "1", "2", "--require-label", "process-improvement", "--project", "demo");
        Assert.Equal(1, refusedAdd.Exit);
        Assert.Contains("task 2 does not have the label \"process-improvement\"", refusedAdd.Err);
        Assert.Contains("empty", (await RunAsync("pool", "list", "--project", "demo")).Out);

        var missing = await RunAsync("pool", "add", "9", "--require-label", "process-improvement", "--project", "demo");
        Assert.Equal(1, missing.Exit);
        Assert.Contains("no task \"9\"", missing.Err);

        Assert.Equal(0, (await RunAsync("pool", "add", "1", "3", "--require-label", "process-improvement", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("pool", "add", "2", "--project", "demo")).Exit);

        var refusedMove = await RunAsync("pool", "move", "2", "1", "--require-label", "process-improvement", "--project", "demo");
        Assert.Equal(1, refusedMove.Exit);
        Assert.Contains("task 2 does not have the label", refusedMove.Err);
        Assert.Equal(0, (await RunAsync("pool", "move", "3", "1", "--require-label", "process-improvement", "--project", "demo")).Exit);

        using var json = JsonDocument.Parse((await RunAsync("pool", "list", "--json", "--project", "demo")).Out);
        Assert.Equal(["3", "1", "2"], json.RootElement.EnumerateArray().Select(e => e.GetProperty("workItemId").GetString()));
    }

    [Fact]
    public async Task Pool_add_skips_a_task_labelled_person_and_says_why()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Record the demo video", "--label", "person", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "A plain task", "--project", "demo")).Exit);

        var only = await RunAsync("pool", "add", "1", "--project", "demo");
        Assert.Equal(1, only.Exit);
        Assert.Contains("labelled \"person\"", only.Out);
        Assert.Contains("empty", (await RunAsync("pool", "list", "--project", "demo")).Out);

        var both = await RunAsync("pool", "add", "1", "2", "--project", "demo");
        Assert.Equal(0, both.Exit);
        Assert.Contains("Task 1 is labelled \"person\"", both.Out);
        Assert.Contains("Added 2.", both.Out);
        using var json = JsonDocument.Parse((await RunAsync("pool", "list", "--json", "--project", "demo")).Out);
        Assert.Equal(["2"], json.RootElement.EnumerateArray().Select(e => e.GetProperty("workItemId").GetString()));
    }

    [Fact]
    public async Task Task_add_and_comment_take_an_unquoted_title_and_text_and_a_label_does_not_swallow_them()
    {
        using var repo = await AddProjectAsync();

        var add = await RunAsync("task", "add", "--label", "process-improvement", "Fix", "the", "merge", "abort", "--project", "demo");
        Assert.Equal(0, add.Exit);
        Assert.Contains("Created task 1: Fix the merge abort", add.Out);
        Assert.Equal(0, (await RunAsync("task", "comment", "1", "Seen", "again", "in", "task", "5", "--project", "demo")).Exit);
        Assert.Contains("process-improvement", (await RunAsync("task", "list", "--label", "process-improvement", "--project", "demo")).Out);
        Assert.Contains("Seen again in task 5", (await RunAsync("task", "show", "1", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Ado_commands_explain_when_the_project_does_not_use_azure_devops()
    {
        using var repo = await AddProjectAsync();

        var preview = await RunAsync("ado", "preview", "--project", "demo");
        var check = await RunAsync("ado", "check", "--project", "demo");

        Assert.Equal(1, preview.Exit);
        Assert.Contains("does not use Azure DevOps", preview.Err);
        Assert.Equal(1, check.Exit);
        Assert.Contains("ado", (await RunAsync("--help")).Out);
    }

    [Fact]
    public async Task Pool_needs_a_registered_project()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "x" });

        var result = await RunAsync("pool", "list", "--project", repo.Root);

        Assert.Equal(2, result.Exit);
        Assert.Contains("registered project", result.Err);
    }

    [Fact]
    public async Task Pool_run_with_a_bad_limit_is_a_usage_error()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(2, (await RunAsync("pool", "run", "--limit", "0", "--project", "demo")).Exit);
    }

    [Fact]
    public async Task List_shows_open_items_with_triage_state_and_pool_membership()
    {
        using var repo = await AddProjectAsync();
        Directory.CreateDirectory(_temp.Combine("ws", "projects", "demo", "tasks"));
        File.WriteAllText(_temp.Combine("ws", "projects", "demo", "tasks", "001-first.md"), "# First task\n\nDo it.\n");
        await RunAsync("pool", "add", "001", "--project", "demo");

        using var json = JsonDocument.Parse((await RunAsync("list", "--json", "--project", "demo")).Out);
        var item = json.RootElement[0];

        Assert.Equal("001", item.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("triage").ValueKind);
        Assert.True(item.GetProperty("inPool").GetBoolean());
        Assert.Contains("not triaged", (await RunAsync("list", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Detached_implement_creates_a_job_and_cancel_stops_only_that_job()
    {
        using var repo = await AddProjectAsync();

        var first = await RunAsync("implement", "1", "--detach", "--project", "demo");
        await RunAsync("implement", "2", "--detach", "--project", "demo");
        Assert.Equal(0, first.Exit);
        Assert.Equal(2, _launcher.Launched.Count);
        Assert.Equal(["implement", "1", "--job"], _launcher.Launched[0].Args.Take(3));
        Assert.Contains("--workspace", _launcher.Launched[0].Args);
        var args = _launcher.Launched[0].Args.ToList();
        Assert.Equal(args[args.IndexOf("--workspace") + 1], _launcher.Folder);   // not the folder of the caller (ADR 0338)

        using var list = JsonDocument.Parse((await RunAsync("job", "list", "--json", "--project", "demo")).Out);
        var ids = list.RootElement.EnumerateArray().ToDictionary(j => j.GetProperty("workItemId").GetString()!, j => j.GetProperty("id").GetString()!);
        Assert.Equal(2, ids.Count);
        Assert.Contains(ids["1"], first.Out);

        Assert.Equal(0, (await RunAsync("job", "cancel", ids["1"], "--project", "demo")).Exit);
        Assert.Equal([_launcher.Pids[0]], _killer.Killed);
        Assert.Contains("cancelled", (await RunAsync("job", "show", ids["1"], "--project", "demo")).Out);
        Assert.Contains("queued", (await RunAsync("job", "show", ids["2"], "--project", "demo")).Out);
        Assert.Equal(1, (await RunAsync("job", "cancel", ids["1"], "--project", "demo")).Exit);
        Assert.Equal(2, (await RunAsync("job", "show", "jmissing", "--project", "demo")).Exit);
    }

    [Fact]
    public async Task Detached_implement_passes_source_and_no_publish_to_the_job()
    {
        using var repo = await AddProjectAsync();

        Assert.Equal(0, (await RunAsync("implement", "1", "--source", "local", "--no-publish", "--detach", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("implement", "2", "--detach", "--project", "demo")).Exit);

        var withOptions = _launcher.Launched[0].Args;
        var source = withOptions.ToList().IndexOf("--source");
        Assert.True(source >= 0);
        Assert.Equal("local", withOptions[source + 1]);
        Assert.Contains("--no-publish", withOptions);
        Assert.DoesNotContain("--source", _launcher.Launched[1].Args);
        Assert.DoesNotContain("--no-publish", _launcher.Launched[1].Args);
    }

    [Fact]
    public async Task A_triage_job_that_cannot_run_ends_failed_with_the_reason()
    {
        using var repo = await AddProjectAsync();
        var jobs = new JobService(new Autopilot.Core.Workspace.Workspace(WorkspacePath), "demo", _ => true);
        var job = jobs.Create("77", JobKinds.Triage);

        var result = await RunAsync("triage", "77", "--job", job.Id, "--project", "demo");

        Assert.Equal(1, result.Exit);
        var after = jobs.Get(job.Id)!;
        Assert.Equal(JobStatus.Failed, after.Status);
        Assert.Equal(JobKinds.Triage, after.Kind);
        Assert.Contains("77", after.Message, StringComparison.Ordinal);
        Assert.Contains("not found", after.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_triage_job_whose_task_is_triaged_by_another_process_waits_for_it_and_ends_succeeded()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Faster", "--project", "demo")).Exit);
        var workspace = new Autopilot.Core.Workspace.Workspace(WorkspacePath);
        var jobs = new JobService(workspace, "demo", _ => true);
        var job = jobs.Create("1", JobKinds.Triage);
        var held = new Autopilot.Core.Pool.TaskRunLock(workspace, _ => true, () => 4242).AcquireTriage("demo", "1", "triage");
        var release = Task.Run(async () =>
        {
            // The other holder lets go only after the command has seen the lock and started waiting for it (its job
            // step says so). A fixed delay let the command start late on a slow runner, find the lock free and triage itself.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline && jobs.Get(job.Id)?.Step?.StartsWith("Waiting for the triage already running", StringComparison.Ordinal) != true)
                await Task.Delay(10); // pause-allowed: bounded poll for the command's own signal
            held.Dispose();
        });

        var result = await RunAsync("triage", "1", "--job", job.Id, "--project", "demo");
        await release;

        Assert.Equal(0, result.Exit);
        var after = jobs.Get(job.Id)!;
        Assert.Equal(JobStatus.Succeeded, after.Status);
        Assert.Equal("Joined the triage that was already running (process 4242).", after.Message);
    }

    [Fact]
    public async Task Detached_implement_refuses_an_unsafe_id()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(2, (await RunAsync("implement", "../x", "--detach", "--project", "demo")).Exit);
        Assert.Empty(_launcher.Launched);
    }

    [Fact]
    public async Task Schedule_prints_the_plan_and_installs_only_with_yes()
    {
        using var repo = await AddProjectAsync();

        var plan = await RunAsync("schedule", "set", "--at", "02:30", "--limit", "4", "--project", "demo");
        Assert.Equal(0, plan.Exit);
        Assert.Contains("02:30", plan.Out);
        Assert.Contains("Nothing was installed", plan.Out);
        Assert.Empty(_scheduler.Jobs);

        var installed = await RunAsync("schedule", "set", "--at", "02:30", "--limit", "4", "--yes", "--project", "demo");
        Assert.Contains("Installed", installed.Out);
        var job = _scheduler.Jobs["autopilot-demo"];
        Assert.Contains("--project demo", job.Command);
        Assert.Contains("pool run --limit 4", job.Command);

        Assert.Contains("It is installed", (await RunAsync("schedule", "show", "--project", "demo")).Out);
        Assert.Contains("Removed", (await RunAsync("schedule", "remove", "--project", "demo")).Out);
        Assert.Empty(_scheduler.Jobs);
        Assert.Contains("No night schedule", (await RunAsync("schedule", "show", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Schedule_refuses_a_bad_time()
    {
        using var repo = await AddProjectAsync();
        var result = await RunAsync("schedule", "set", "--at", "25:99", "--yes", "--project", "demo");
        Assert.NotEqual(0, result.Exit);
        Assert.Empty(_scheduler.Jobs);
    }

    [Fact]
    public async Task Stats_and_decide_count_agreement_without_a_run_when_empty()
    {
        using var repo = await AddProjectAsync();

        Assert.Contains("No decision yet", (await RunAsync("stats", "--project", "demo")).Out);
        Assert.Equal(1, (await RunAsync("decide", "5", "merged", "--project", "demo")).Exit);
        using var json = JsonDocument.Parse((await RunAsync("stats", "--json", "--project", "demo")).Out);
        Assert.Equal(0, json.RootElement.GetProperty("totalRuns").GetInt32());
        Assert.Equal(2, (await RunAsync("decide", "5", "maybe", "--project", "demo")).Exit);
    }

    private sealed class FakeScheduler : IScheduler
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.ContainsKey(name));
    }

    private sealed class FakeLauncher : IJobLauncher
    {
        public List<(string File, IReadOnlyList<string> Args)> Launched { get; } = [];

        public List<int> Pids { get; } = [];

        /// <summary>The working folder of the last start.</summary>
        public string? Folder { get; private set; }

        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Folder = workingDirectory;
            Launched.Add((fileName, arguments));
            var pid = 9000 + Launched.Count;
            Pids.Add(pid);
            return pid;
        }
    }

    private sealed class FakeKiller : IProcessKiller
    {
        public List<int> Killed { get; } = [];

        public void Kill(int pid) => Killed.Add(pid);
    }
}
