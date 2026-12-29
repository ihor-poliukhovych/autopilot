using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0289: the look of the intake run, when no pool runs, also keeps auto-merge bound to the judged commit.</summary>
public sealed class IntakeAutoMergeGuardTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public async Task The_intake_look_switches_auto_merge_off_when_the_head_is_not_the_judged_commit()
    {
        using var repo = await TestRepo.CreateAsync();
        var remote = await ProcessRunner.RunAsync("git", ["remote", "add", "origin", "https://github.com/acme/widgets.git"], repo.Root);
        Assert.True(remote.Succeeded, remote.Output);
        var context = new CliContext(TextReader.Null, new StringWriter(), new StringWriter()) { DoctorChecksTools = false };
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--workspace", _temp.Combine("ws")], context));
        var workspace = new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var task = tasks.Add("Add the thing");
        new RunStore(workspace, "demo").Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", $"autopilot/{task.Number}", "https://github.com/acme/widgets/pull/7",
            new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        var store = new AutoMergeStore(workspace.ProjectFolder("demo"));
        store.Set(task.Id, new AutoMergeDecision(true, "auto-merge on", "aaaaaaaaaaaa1111"));
        var calls = new List<string>();
        var target = new ProjectTarget(repo.Root, workspace.ProjectFolder("demo"), new ProjectRegistry(workspace).Get("demo"), workspace);

        await IntakeConflictCheck.RunAsync(target, ConfigLoader.Load(target.RepoRoot, target.DataFolder), new PoolStateStore(workspace, "demo"), new PoolService(workspace, "demo"),
            TimeProvider.System, default, (file, arguments, _, _, _, _) =>
            {
                var list = arguments.ToList();
                calls.Add($"{file} {string.Join(' ', list)}");
                var output = list[1] == "list"
                    ? """[{"title":"x","url":"https://github.com/acme/widgets/pull/7","state":"OPEN","headRefName":"autopilot/1","headRefOid":"bbbbbbbbbbbb2222","isCrossRepository":false,"autoMergeRequest":{}}]"""
                    : string.Empty;
                return Task.FromResult(new ProcessResult(0, output, string.Empty, output, false, TimeSpan.Zero));
            });

        Assert.Contains("gh pr merge https://github.com/acme/widgets/pull/7 --disable-auto", calls);
        Assert.False(store.Get(task.Id)!.On);
    }

    private sealed class ConflictingPull(string headSha) : ITaskPullRequestSource
    {
        public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct) =>
            Task.FromResult(new TaskPullRequestListing([new TaskPullRequest("#1 Add the thing", "https://github.com/acme/widgets/pull/7", "OPEN",
                Head: "autopilot/1", Mergeable: "CONFLICTING", HeadSha: headSha, AutoMergeOn: true)], null));

        public Task<string?> FailureLogAsync(TaskPullRequestCheck check, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    /// <summary>The real facts' seam: the changes are git's own, and the evidence the gate gave is kept.</summary>
    private sealed class RecordingFacts(Autopilot.Core.Git.GitClient git, string[]? flaky = null) : Autopilot.Core.Facts.IGateFactsCollector
    {
        public List<IReadOnlyList<string>?> TaskPaths { get; } = [];

        public async Task<Autopilot.Core.Gate.GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            TaskPaths.Add(evidence.Triage?.TaskPaths);
            return new(await git.GetChangesAsync(baseCommit, headCommit, ct), new Autopilot.Core.Gate.TestFacts(true, true, 1, 1, 0, "fake") { FlakyTests = flaky ?? [] }, evidence);
        }
    }

    // Task 1297: PoolUnattendedCommands builds the conflict update through IntakeConflictCheck.CreateRequeue.
    [Theory]
    [InlineData("src/**", true)]
    [InlineData("docs/**", false)]
    public async Task The_conflict_update_of_a_pool_run_gets_the_gate_facts_the_task_paths_and_the_auto_merge_switch_off(string taskPaths, bool pushed)
    {
        using var wired = await WiredAsync(taskPaths, flaky: ["Shop.Tests.Flaky_one"]);

        await wired.RunAsync();

        // The real facts got the task's paths from the stored triage result.
        Assert.Equal([taskPaths], Assert.Single(wired.Facts.TaskPaths));
        var remoteHead = await wired.RemoteHeadAsync();
        if (pushed)
        {
            // Auto-merge was switched off while the remote branch still had the old head, then the update was pushed.
            Assert.Equal([wired.TaskHead], wired.RemoteHeadAtSwitchOff);
            Assert.NotEqual(wired.TaskHead, remoteHead);
            Assert.False(wired.AutoMerge.Get(wired.Task.Id)!.On);
            // The pushed commit is stored as the pool's own, and the warning of the gate is in the pool's output.
            Assert.True(new PushedHeadStore(wired.Workspace, "demo").WasPushed(wired.Task.Id, "autopilot/1", remoteHead));
            Assert.Contains("conflict update gate warning", wired.Output.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(wired.RemoteHeadAtSwitchOff);
            Assert.Equal(wired.TaskHead, remoteHead);
            Assert.Contains(wired.Comments(), c => c.Contains("[scope.task-paths]", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_conflict_update_of_a_pool_run_reads_the_red_test_record_of_the_run_folder(bool recorded)
    {
        using var wired = await WiredAsync("src/**", redTest: true);
        if (recorded)
        {
            var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(wired.Repo.Root, wired.Task.Id, wired.Workspace.ProjectFolder("demo"));
            Directory.CreateDirectory(folder);
            await Autopilot.Core.Gate.RedTestFiles.SaveAsync(new Autopilot.Core.Git.GitClient(wired.Repo.Root), folder,
                $"{wired.TaskHead}~1", wired.TaskHead, [], ["tests/**"], default);
        }

        await wired.RunAsync();

        Assert.Equal(!recorded, await wired.RemoteHeadAsync() == wired.TaskHead);
        Assert.Equal(!recorded, wired.Comments().Any(c => c.Contains("[scope.task-paths]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_conflict_update_of_a_pool_run_confirms_the_claim_of_the_task_source_before_it_pushes()
    {
        using var wired = await WiredAsync("src/**", sourceId: "tasksource:t-7");
        // A claim file that cannot be read confirms no claim.
        File.WriteAllText(Path.Combine(wired.Workspace.ProjectFolder("demo"), "source-claims.json"), "not json");

        await wired.RunAsync();

        Assert.Single(wired.Facts.TaskPaths);
        Assert.Empty(wired.RemoteHeadAtSwitchOff);
        Assert.Equal(wired.TaskHead, await wired.RemoteHeadAsync());
    }

    [Fact]
    public async Task The_conflict_update_of_a_pool_run_checks_the_triage_before_the_paid_agent_run()
    {
        using var wired = await WiredAsync("src/**", codeConflict: true, triaged: false);

        await wired.RunAsync();

        Assert.Equal(0, wired.AgentRuns);
        Assert.Contains(wired.Comments(), c => c.Contains("the gate would refuse the update", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_agent_of_a_pool_run_gets_the_task_and_the_conflicting_files()
    {
        using var wired = await WiredAsync("src/**", codeConflict: true);

        await wired.RunAsync();

        Assert.Equal(1, wired.AgentRuns);
        Assert.Equal((wired.Task.Id, "src/b.txt"), wired.Resolved);
        Assert.NotEqual(wired.TaskHead, await wired.RemoteHeadAsync());
    }

    private sealed class Wired : IDisposable
    {
        public required TestRepo Repo { get; init; }
        public required string Remote { get; init; }
        public required string TaskHead { get; init; }
        public required string MainHead { get; init; }
        public required Autopilot.Core.Workspace.Workspace Workspace { get; init; }
        public required LocalTaskService Tasks { get; init; }
        public required LocalTask Task { get; init; }
        public required AutoMergeStore AutoMerge { get; init; }
        public required RecordingFacts Facts { get; init; }
        public required StringWriter Output { get; init; }
        public List<string> RemoteHeadAtSwitchOff { get; } = [];
        public int AgentRuns { get; set; }
        public (string Task, string Files) Resolved { get; set; }
        public PoolConflictRequeue Requeue { get; set; } = null!;

        public System.Threading.Tasks.Task RunAsync() => Requeue.RunAsync("run1", MainHead, DateTimeOffset.UtcNow);

        public async Task<string> RemoteHeadAsync() => (await ProcessRunner.RunAsync("git", ["rev-parse", "autopilot/1"], Remote)).StandardOutput.Trim();

        public IEnumerable<string> Comments() => Tasks.Show(Task.Number)!.Comments.Select(c => c.Body);

        public void Dispose() => Repo.Dispose();
    }

    private async Task<Wired> WiredAsync(string taskPaths, bool codeConflict = false, bool triaged = true, string? sourceId = null, string[]? flaky = null, bool redTest = false)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.txt"] = "base\n", ["docs/x.txt"] = "base\n" });
        var remote = _temp.Combine("remote.git");
        Directory.CreateDirectory(remote);
        Assert.True((await ProcessRunner.RunAsync("git", ["init", "--bare", "--quiet", "-b", "main"], remote)).Succeeded);
        await repo.GitAsync("remote", "add", "origin", remote);
        await repo.GitAsync("push", "--quiet", "origin", "main");
        await repo.GitAsync("checkout", "--quiet", "-b", "autopilot/1");
        repo.Write("src/b.txt", "task\n");
        if (redTest)
        {
            repo.Write("tests/NewTests.cs", "// red\n");
        }
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "task");
        await repo.GitAsync("push", "--quiet", "origin", "autopilot/1");
        var taskHead = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        await repo.GitAsync("checkout", "--quiet", "main");
        repo.Write("docs/x.txt", "main\n");
        if (codeConflict)
        {
            repo.Write("src/b.txt", "main\n");
        }
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "main moves");
        await repo.GitAsync("push", "--quiet", "origin", "main");
        var mainHead = (await repo.GitAsync("rev-parse", "HEAD")).Trim();

        var output = new StringWriter();
        var facts = new RecordingFacts(new Autopilot.Core.Git.GitClient(repo.Root), flaky);
        var context = new CliContext(TextReader.Null, output, new StringWriter()) { DoctorChecksTools = false, FactsCollectorFactory = _ => facts };
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--workspace", _temp.Combine("ws")], context));
        var workspace = new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var task = sourceId is null ? tasks.Add("Add the thing") : tasks.Import(new TaskImport(sourceId, "Add the thing", string.Empty, [], false, null, 7)).Task;
        var target = new ProjectTarget(repo.Root, workspace.ProjectFolder("demo"), new ProjectRegistry(workspace).Get("demo"), workspace);
        new RunStore(workspace, "demo").Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", "autopilot/1", "https://github.com/acme/widgets/pull/7",
            new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        var item = new WorkItem(task.Id, task.Title, string.Empty, []);
        if (triaged)
        {
            await new Autopilot.Core.Local.TriageStore(repo.Root, target.DataFolder).SaveAsync(item,
                new TriageResult(TriageLabel.AgentReady, "ready", [], RiskLevel.Low) { TaskPaths = [taskPaths] }, default);
        }

        new PushedHeadStore(workspace, "demo").Record(task.Id, "autopilot/1", taskHead, DateTimeOffset.UtcNow);
        var store = new AutoMergeStore(workspace.ProjectFolder("demo"));
        store.Set(task.Id, new AutoMergeDecision(true, "auto-merge on", taskHead));
        var config = new AutopilotConfig { WritablePaths = ["src/**", "docs/**", "tests/**"], Gate = new Autopilot.Core.Config.GateConfig { RequireTestChange = false } };

        var wired = new Wired
        {
            Repo = repo, Remote = remote, TaskHead = taskHead, MainHead = mainHead, Workspace = workspace, Tasks = tasks,
            Task = task, AutoMerge = store, Facts = facts, Output = output,
        };
        (wired.Requeue, _) = IntakeConflictCheck.CreateRequeue(target, context, config, new Autopilot.Core.Git.GitClient(repo.Root), repo.WorktreeRoot, tasks,
            new ConflictingPull(taskHead), (_, _) => System.Threading.Tasks.Task.FromResult<WorkItem?>(item),
            (resolving, worktree, files, _) =>
            {
                wired.AgentRuns++;
                wired.Resolved = (resolving.Id, string.Join(',', files));
                File.WriteAllText(Path.Combine(worktree, "src", "b.txt"), "resolved\n");
                return System.Threading.Tasks.Task.FromResult(true);
            },
            new PoolStateStore(workspace, "demo"), "run1", TimeProvider.System, (file, arguments, _, _, _, _) =>
            {
                wired.RemoteHeadAtSwitchOff.Add(File.ReadAllText(Path.Combine(remote, "refs", "heads", "autopilot", "1")).Trim());
                Assert.Equal("gh pr merge https://github.com/acme/widgets/pull/7 --disable-auto", $"{file} {string.Join(' ', arguments)}");
                return System.Threading.Tasks.Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
            });
        return wired;
    }
}
