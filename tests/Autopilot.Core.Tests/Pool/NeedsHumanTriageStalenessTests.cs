using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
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
        var setup = await CreateAsync(integrationOn: false);
        await MoveAsync(setup);

        var triage = await setup.Tasks.TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.Missing, triage.State);
        Assert.Equal("The base branch moved since the task was triaged.", triage.Detail);
    }

    [Fact]
    public async Task An_unanswered_needs_human_triage_is_stale_once_the_integration_branch_moved_and_the_message_says_integration()
    {
        var setup = await CreateAsync(integrationOn: true);
        await MoveAsync(setup);

        var triage = await setup.Tasks.TriageStateAsync(Id, CancellationToken.None);

        Assert.Equal(PoolTriageState.Missing, triage.State);
        Assert.Equal("The integration branch moved since the task was triaged.", triage.Detail);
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

        Assert.Equal(PoolTriageState.Missing, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
    }

    [Theory]
    [InlineData("Carrying task T-1 (merged earlier into an integration branch that never reached main) into integration/y failed: conflict. The task is back in the pool.")]
    [InlineData("The self-check saw a failing build: fix it first.")]
    public async Task A_note_that_is_not_an_answer_does_not_keep_the_triage_current(string note)
    {
        var setup = await CreateAsync(integrationOn: false);
        setup.State.AddNote(Id, note, DateTimeOffset.UtcNow.AddMinutes(1));
        await MoveAsync(setup);

        Assert.Equal(PoolTriageState.Missing, (await setup.Tasks.TriageStateAsync(Id, CancellationToken.None)).State);
    }
}
