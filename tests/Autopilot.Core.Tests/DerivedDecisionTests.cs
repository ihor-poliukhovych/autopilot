using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 1068: the person's decision is worked out from what happened to the change, with no command.</summary>
public sealed class DerivedDecisionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly LocalTaskService _tasks;
    private readonly RunStore _runs;
    private readonly GitClient _git;
    private readonly MergedTaskCloser _closer;
    private (string Ref, IReadOnlyList<IntegrationMerge> Merges)? _integration;

    public DerivedDecisionTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(_repo);
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(workspace, "shop");
        _runs = new RunStore(workspace, "shop");
        _git = new GitClient(_repo);
        Git("init", "-q", "-b", "main");
        new ProjectRegistry(workspace).Add(new NewProject("shop", _repo, TaskSource: ProjectRegistry.LocalSource));
        Git("config", "user.email", "t@example.com");
        Git("config", "user.name", "t");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a");
        Git("add", ".");
        Git("commit", "-q", "-m", "init");
        _closer = new MergedTaskCloser(_tasks, _runs, new PoolStateStore(workspace, "shop"), new PoolService(workspace, "shop"), _git, "main",
            integration: () => _integration);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Git(params string[] args)
    {
        var result = GitClient.RunAsync(_repo, args).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, string.Join(' ', args) + ": " + result.StandardError);
        return result.StandardOutput.Trim();
    }

    /// <summary>A task whose branch holds one commit, the gated head, with a run that stored it.</summary>
    private (LocalTask Task, string Branch, string Gated) GatedTask(string title, GateOutcome gate = GateOutcome.Passed)
    {
        var task = _tasks.Add(title);
        var branch = $"autopilot/{task.Number}";
        Git("checkout", "-q", "-b", branch, "main");
        File.WriteAllText(Path.Combine(_repo, $"t{task.Number}.txt"), title);
        Git("add", ".");
        Git("commit", "-q", "-m", $"feat: {title}");
        var gated = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "main");
        _runs.Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", branch, null, new GateDecision(gate, [])) { HeadCommit = gated }, DateTimeOffset.UtcNow);
        return (task, branch, gated);
    }

    private void MergeIntoMain(LocalTask task, string branch) =>
        Git("merge", "-q", "--no-ff", "-m", $"chore: merge task {task.Number}", branch);

    private RunRecord Run(LocalTask task) => _runs.LastRuns()[task.Id];

    [Fact]
    public async Task A_task_merged_unchanged_counts_as_agreed_without_any_command()
    {
        var (task, branch, _) = GatedTask("unchanged");
        MergeIntoMain(task, branch);

        await _closer.CloseReleasedAsync();

        Assert.Equal(HumanDecision.Merged, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.Merged, Run(task).DecisionSource);
        Assert.Equal(1, _runs.Stats().Agreed);
        Assert.Equal(1.0, _runs.Stats().AgreementRate);
        Assert.Equal(0, _runs.Stats().AgreedWithChanges);
    }

    [Fact]
    public async Task A_commit_on_the_branch_after_the_gated_head_marks_it_agreed_with_changes()
    {
        var (task, branch, _) = GatedTask("changed by a person");
        Git("checkout", "-q", branch);
        File.WriteAllText(Path.Combine(_repo, "fix.txt"), "by hand");
        Git("add", ".");
        Git("commit", "-q", "-m", "fix: by hand");
        Git("checkout", "-q", "main");
        MergeIntoMain(task, branch);

        await _closer.CloseReleasedAsync();

        Assert.Equal(HumanDecision.Merged, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.MergedWithChanges, Run(task).DecisionSource);
        Assert.Equal(1, _runs.Stats().AgreedWithChanges);
        Assert.Contains("merged after a person changed it", Run(task).DecisionText);
    }

    [Fact]
    public async Task A_decision_a_person_recorded_is_kept()
    {
        var (task, branch, _) = GatedTask("overridden");
        _runs.RecordDecision(Run(task).Id, HumanDecision.Rejected);
        MergeIntoMain(task, branch);

        await _closer.CloseReleasedAsync();

        Assert.Equal(HumanDecision.Rejected, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.Person, Run(task).DecisionSource);
    }

    [Fact]
    public async Task A_task_taken_out_of_the_integration_branch_counts_as_disagreed()
    {
        var (task, branch, gated) = GatedTask("taken out");
        Git("branch", "integration/1", "main");
        Git("checkout", "-q", "integration/1");
        Git("merge", "-q", "--no-ff", "-m", "merge task", branch);
        var merge = Git("rev-parse", "HEAD");
        _integration = ("integration/1", [new IntegrationMerge(task.Id, branch, merge, DateTimeOffset.UtcNow)]);
        Git("checkout", "-q", "main");

        await _closer.ScanIntegrationAsync();
        Assert.Null(Run(task).HumanDecision);

        Git("branch", "-f", "integration/1", "main");
        await _closer.ScanIntegrationAsync();

        Assert.Equal(HumanDecision.Rejected, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.TakenOut, Run(task).DecisionSource);
        Assert.Equal(1, _runs.Stats().GateTooLenient);
        Assert.NotEqual(gated, merge);
    }

    [Fact]
    public async Task A_task_reverted_in_the_integration_branch_counts_as_disagreed()
    {
        var (task, branch, _) = GatedTask("reverted");
        Git("checkout", "-q", "-b", "integration/2", "main");
        Git("merge", "-q", "--no-ff", "-m", "merge task", branch);
        var merge = Git("rev-parse", "HEAD");
        _integration = ("integration/2", [new IntegrationMerge(task.Id, branch, merge, DateTimeOffset.UtcNow)]);
        Git("revert", "-m", "1", "--no-edit", merge);
        Git("checkout", "-q", "main");

        await _closer.ScanIntegrationAsync();

        Assert.Equal(HumanDecision.Rejected, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.Reverted, Run(task).DecisionSource);
    }

    [Fact]
    public async Task A_task_closed_with_its_branch_not_in_the_base_counts_as_disagreed()
    {
        var (task, _, _) = GatedTask("closed unmerged");

        var result = await _closer.CloseWithMergeAsync(task.Number, null, "person");

        Assert.True(result.Changed);
        Assert.Equal(HumanDecision.Rejected, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.ClosedUnmerged, Run(task).DecisionSource);
    }

    [Fact]
    public async Task A_task_merged_into_local_main_and_closed_before_the_push_counts_as_agreed()
    {
        // origin/main stays at the first commit: nothing is pushed.
        Git("update-ref", "refs/remotes/origin/main", "main");
        var (task, branch, _) = GatedTask("merged locally");
        MergeIntoMain(task, branch);

        var result = await _closer.CloseWithMergeAsync(task.Number, null, "person");

        Assert.True(result.Changed);
        Assert.Equal(HumanDecision.Merged, Run(task).HumanDecision);
        Assert.Equal(DecisionSource.Merged, Run(task).DecisionSource);
        Assert.Equal(1, _runs.Stats().Agreed);
        Assert.Equal(0, _runs.Stats().GateTooLenient);
    }

    [Fact]
    public async Task A_task_that_never_reached_the_gate_gets_no_decision()
    {
        var task = _tasks.Add("no run");

        await _closer.CloseWithMergeAsync(task.Number, null, "person");

        Assert.Empty(_runs.LastRuns());
    }

    [Fact]
    public void Decide_stays_an_override_marked_as_set_by_a_person()
    {
        var (task, _, _) = GatedTask("by hand");
        Assert.True(_runs.RecordDerivedDecision(Run(task).Id, HumanDecision.Rejected, DecisionSource.ClosedUnmerged));

        Assert.True(_runs.RecordDecision(Run(task).Id, HumanDecision.Merged));

        Assert.Equal(DecisionSource.Person, Run(task).DecisionSource);
        Assert.False(_runs.RecordDerivedDecision(Run(task).Id, HumanDecision.Rejected, DecisionSource.TakenOut));
        Assert.Equal(HumanDecision.Merged, Run(task).HumanDecision);
    }
}
