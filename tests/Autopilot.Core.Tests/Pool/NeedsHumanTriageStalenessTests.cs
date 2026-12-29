using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// Issue 375: a stored needs-human triage is out of date once the branch it read the code from moved, except when
/// its question was answered after the triage. The message names the branch that was compared.
/// </summary>
public sealed class NeedsHumanTriageStalenessTests : IDisposable
{
    private const string Id = "T-1";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly WorkItem _item = new(Id, "Show the tree", "Show the tree in the UI.", []);

    private sealed class OneItem(WorkItem item) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(id == item.Id ? item : null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_temp))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_temp, recursive: true);
    }

    private sealed record Setup(PipelinePoolTasks Tasks, PoolStateStore State, GitClient Git, string Branch, string Root);

    private async Task<string> GitAsync(string root, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, root);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput.Trim();
    }

    // A repository, a needs-human triage stored at its current commit, and the pool tasks over it.
    private async Task<Setup> CreateAsync(bool integrationOn)
    {
        var root = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(root);
        var git = new GitClient(root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(root, args);
        }

        File.WriteAllText(Path.Combine(root, "a.txt"), "a\n");
        await git.CommitAllAsync(root, "initial");

        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var state = new PoolStateStore(workspace, "demo");
        var config = new AutopilotConfig
        {
            BaseBranch = "main",
            Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = integrationOn, Branch = "integration/x" } },
        };
        IntegrationService? integration = null;
        var branch = "main";
        if (integrationOn)
        {
            integration = new IntegrationService(workspace, "demo", git, config, Path.Combine(_temp, "worktrees"), (_, _) => Task.FromResult((true, string.Empty)));
            branch = (await integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None))!;
        }

        var triage = new TriageStore(root, Path.Combine(_temp, "data"));
        await triage.SaveAsync(_item, new TriageResult(TriageLabel.NeedsHuman, "src/Tree.cs does not exist.", [], RiskLevel.Low), CancellationToken.None);
        await triage.SaveBaseCommitAsync(Id, (await git.ResolveBranchAsync(branch))!.Commit, CancellationToken.None);
        var tasks = new PipelinePoolTasks(null!, new OneItem(_item), triage, null, git, config, integration, state);
        return new Setup(tasks, state, git, branch, root);
    }

    // A commit on top of a branch, without a checkout.
    private async Task MoveAsync(Setup setup)
    {
        var commit = await GitAsync(setup.Root, "commit-tree", setup.Branch + "^{tree}", "-p", setup.Branch, "-m", "merge a task");
        await GitAsync(setup.Root, "update-ref", "refs/heads/" + setup.Branch, commit);
    }

    [Fact]
    public async Task An_unanswered_needs_human_triage_is_current_while_the_branch_did_not_move()
    {
        var setup = await CreateAsync(integrationOn: false);

        Assert.Equal(PoolTriageState.NeedsHuman, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
    }

    [Fact]
    public async Task An_unanswered_needs_human_triage_is_stale_once_the_base_branch_moved_and_the_message_says_base()
    {
        // ADR 0212 supersedes the branch-moved rule of ADR 0131: the question waits for a person, so it stays current.
        var setup = await CreateAsync(integrationOn: false);
        await MoveAsync(setup);

        var triage = await setup.Tasks.TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.NeedsHuman, triage.State);
        Assert.Equal("src/Tree.cs does not exist.", triage.Detail);
        await AssertEditedTextIsMissingAsync(setup);
    }

    // The old rule made a moved branch stale; now only an edit of the text (or the labels) does.
    private async Task AssertEditedTextIsMissingAsync(Setup setup)
    {
        var edited = await TasksFor(setup, _item with { Body = "Show the tree in the UI, and sort it." }).TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.Missing, edited.State);
        Assert.Equal("The text of the task changed since it was triaged.", edited.Detail);
        Assert.Equal("the task text changed", edited.Why);
    }

    [Fact]
    public async Task An_unanswered_needs_human_triage_is_stale_once_the_integration_branch_moved_and_the_message_says_integration()
    {
        var setup = await CreateAsync(integrationOn: true);
        await MoveAsync(setup);

        var triage = await setup.Tasks.TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.NeedsHuman, triage.State);
        Assert.Equal("src/Tree.cs does not exist.", triage.Detail);
        await AssertEditedTextIsMissingAsync(setup);
    }

    [Fact]
    public async Task With_integration_off_and_a_stored_integration_branch_the_base_branch_is_compared()
    {
        var setup = await CreateAsync(integrationOn: true);
        var off = new AutopilotConfig
        {
            BaseBranch = "main",
            Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = false, Branch = "integration/x" } },
        };
        var integration = new IntegrationService(new Ws(Path.Combine(_temp, "ws")), "demo", setup.Git, off, Path.Combine(_temp, "worktrees"), (_, _) => Task.FromResult((true, string.Empty)));
        Assert.NotNull(integration.CurrentBranch());
        var tasks = new PipelinePoolTasks(null!, new OneItem(_item), new TriageStore(setup.Root, Path.Combine(_temp, "data")), null, setup.Git, off, integration, setup.State);
        await new TriageStore(setup.Root, Path.Combine(_temp, "data")).SaveBaseCommitAsync(Id, (await setup.Git.ResolveBranchAsync("main"))!.Commit, CancellationToken.None);
        Assert.Equal(PoolTriageState.NeedsHuman, (await tasks.TriageStateAsync(Id, CancellationToken.None)).State);

        await GitAsync(setup.Root, "update-ref", "refs/heads/main", await GitAsync(setup.Root, "commit-tree", "main^{tree}", "-p", "main", "-m", "unrelated"));
        var triage = await tasks.TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.NeedsHuman, triage.State);
        await AssertEditedTextIsMissingAsync(setup);
    }

    [Fact]
    public async Task A_triage_recorded_at_origin_base_is_current_while_local_base_is_behind_it()
    {
        var setup = await CreateAsync(integrationOn: false);
        await GitAsync(setup.Root, "remote", "add", "origin", Path.Combine(_temp, "nowhere"));
        var ahead = await GitAsync(setup.Root, "commit-tree", "main^{tree}", "-p", "main", "-m", "merged on the remote");
        await GitAsync(setup.Root, "update-ref", "refs/remotes/origin/main", ahead);
        await new TriageStore(setup.Root, Path.Combine(_temp, "data")).SaveBaseCommitAsync(Id, ahead, CancellationToken.None);

        Assert.Equal(PoolTriageState.NeedsHuman, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
    }

    // The real tasks, except that the triage agent is played here: it reads the base commit when it starts, the branch
    // moves while it runs (first time only), and it stores its result at the commit it read.
    private sealed class MovingTriageTasks(Setup setup, WorkItem item, Func<Task> move) : IPoolTasks
    {
        public int Triages { get; private set; }

        public Task<PoolTaskInfo?> DescribeAsync(string id, CancellationToken ct) =>
            Task.FromResult<PoolTaskInfo?>(new PoolTaskInfo(item.Title, item.Body, ["src/**"], []));

        public Task<PoolTriage> TriageStateAsync(string id, CancellationToken ct) => setup.Tasks.TriageStateAsync(id, ct);

        public Task AnswerAsync(string id, string text, CancellationToken ct) => Task.CompletedTask;

        public async Task<PoolTriage> RetriageAsync(string id, CancellationToken ct)
        {
            var store = new TriageStore(setup.Root, Path.Combine(Path.GetDirectoryName(setup.Root)!, "data"));
            var readAt = (await setup.Git.ResolveBranchAsync("main"))!.Commit;
            if (++Triages == 1)
            {
                await move();
            }

            var label = Triages == 1 ? TriageLabel.NeedsHuman : TriageLabel.AgentReady;
            await store.SaveAsync(item, new TriageResult(label, "Still unclear.", [], RiskLevel.Low), ct);
            await store.SaveBaseCommitAsync(id, readAt, ct);
            return await setup.Tasks.TriageStateAsync(id, ct);
        }

        public Task PrepareRetryAsync(string id, CancellationToken ct) => Task.CompletedTask;

        public Task<string> CreateBugAsync(string sourceId, string title, string body, CancellationToken ct) => Task.FromResult("bug");

        public Task<IntegrationResult?> IntegrateAsync(ImplementResult result, CancellationToken ct, Action? merging = null, Action? verifying = null) =>
            Task.FromResult<IntegrationResult?>(null);
    }

    [Fact]
    public async Task A_needs_human_task_whose_base_branch_moves_during_its_triage_is_triaged_again_and_runs_not_parked()
    {
        var setup = await CreateAsync(integrationOn: false);
        // The stored needs-human result was made with other labels, so it is stale and the pool triages (a moved branch alone would not).
        await new TriageStore(setup.Root, Path.Combine(_temp, "data")).SaveAsync(_item with { Labels = ["old"] },
            new TriageResult(TriageLabel.NeedsHuman, "Unclear.", [], RiskLevel.Low), CancellationToken.None);
        var tasks = new MovingTriageTasks(setup, _item, () => MoveAsync(setup));
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var pool = new PoolService(workspace, "demo");
        pool.Add(Id);
        var runner = new PoolRunner(pool, new RunStore(workspace, "demo"), new ProjectRunLock(workspace, _ => false), "demo",
            (task, _) => Task.FromResult(new ImplementResult(task, ImplementOutcome.Published, "ok", "autopilot/" + task)),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true },
                Master = new FakeMaster(),
                Tasks = tasks,
                State = setup.State,
                TaskLock = new TaskRunLock(workspace, _ => false),
                PollInterval = TimeSpan.FromMilliseconds(20),
            });

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        // ADR 0212: the base moved while the triage ran, yet the needs-human result stays current: one triage, no loop,
        // and the question waits for a person (this master gives no answer).
        Assert.Equal(1, tasks.Triages);
        Assert.Empty(result.Done);
        var parked = Assert.Single(setup.State.Parked());
        Assert.DoesNotContain("kept moving", parked.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answered_needs_human_triage_stays_current_after_the_branch_moved(bool integrationOn)
    {
        var setup = await CreateAsync(integrationOn);
        await MoveAsync(setup);
        await setup.Tasks.AnswerAsync(Id, MasterGuard.AnswerLine(new MasterAnswer(true, 1, string.Empty, string.Empty, PoolCategories.Other, true), "Fits the code.", ["First"]), CancellationToken.None);

        Assert.Equal(PoolTriageState.NeedsHuman, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
    }

    [Fact]
    public async Task An_answer_older_than_the_triage_does_not_keep_it_current()
    {
        var setup = await CreateAsync(integrationOn: false);
        setup.State.AddNote(Id, "Answer: option 1 (pool master) Reason: old.", DateTimeOffset.UtcNow.AddDays(-1));
        await MoveAsync(setup);

        // ADR 0212: a moved branch alone never makes a needs-human triage stale, answered or not.
        Assert.Equal(PoolTriageState.NeedsHuman, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
        await AssertEditedTextIsMissingAsync(setup);
    }

    [Theory]
    [InlineData("Carrying task T-1 (merged earlier into an integration branch that never reached main) into integration/y failed: conflict. The task is back in the pool.")]
    [InlineData("The self-check saw a failing build: fix it first.")]
    public async Task A_note_that_is_not_an_answer_does_not_keep_the_triage_current(string note)
    {
        var setup = await CreateAsync(integrationOn: false);
        setup.State.AddNote(Id, note, DateTimeOffset.UtcNow.AddMinutes(1));
        await MoveAsync(setup);

        Assert.Equal(PoolTriageState.NeedsHuman, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
        await AssertEditedTextIsMissingAsync(setup);
    }

    private PipelinePoolTasks TasksFor(Setup setup, WorkItem item) =>
        new(null!, new OneItem(item), new TriageStore(setup.Root, Path.Combine(_temp, "data")), null, setup.Git, new AutopilotConfig { BaseBranch = "main" }, null, setup.State);

    [Fact]
    public async Task A_needs_human_triage_is_missing_when_the_text_or_the_labels_changed_and_an_agent_ready_one_ignores_labels()
    {
        var setup = await CreateAsync(integrationOn: false);
        await MoveAsync(setup);

        var text = await TasksFor(setup, _item with { Body = "Show the tree in the UI, and sort it." }).TriageStateAsync(Id, CancellationToken.None);
        var labels = await TasksFor(setup, _item with { Labels = ["risk"] }).TriageStateAsync(Id, CancellationToken.None);
        var sameLabelsOtherCase = await TasksFor(setup, _item).TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.Missing, text.State);
        Assert.Equal("the task text changed", text.Why);
        Assert.Equal(PoolTriageState.Missing, labels.State);
        Assert.Equal("the task labels changed", labels.Why);
        Assert.Equal(PoolTriageState.NeedsHuman, sameLabelsOtherCase.State);

        var ready = new TriageStore(setup.Root, Path.Combine(_temp, "data"));
        await ready.SaveAsync(_item, new TriageResult(TriageLabel.AgentReady, "Clear.", [], RiskLevel.Low), CancellationToken.None);
        Assert.Equal(PoolTriageState.AgentReady, (await TasksFor(setup, _item with { Labels = ["risk"] }).TriageStateAsync(Id, CancellationToken.None)).State);
    }

    [Fact]
    public async Task A_task_whose_base_gets_commits_between_cycles_is_triaged_once()
    {
        var setup = await CreateAsync(integrationOn: false);
        // The stored result was made with other labels, so the first pass triages again; later passes find it current.
        await new TriageStore(setup.Root, Path.Combine(_temp, "data")).SaveAsync(_item with { Labels = ["old"] },
            new TriageResult(TriageLabel.NeedsHuman, "Unclear.", [], RiskLevel.Low), CancellationToken.None);
        var tasks = new MovingTriageTasks(setup, _item, () => MoveAsync(setup));
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var pool = new PoolService(workspace, "demo");
        var runner = new PoolRunner(pool, new RunStore(workspace, "demo"), new ProjectRunLock(workspace, _ => false), "demo",
            (task, _) => Task.FromResult(new ImplementResult(task, ImplementOutcome.Published, "ok", "autopilot/" + task)),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true },
                Master = null,
                Tasks = tasks,
                State = setup.State,
                TaskLock = new TaskRunLock(workspace, _ => false),
                PollInterval = TimeSpan.FromMilliseconds(20),
            });

        for (var cycle = 0; cycle < 3; cycle++)
        {
            pool.Add(Id);
            await runner.RunAsync(null, Path.Combine(_temp, "report" + cycle), CancellationToken.None);
            await MoveAsync(setup);
        }

        Assert.Equal(1, tasks.Triages);
    }
}
