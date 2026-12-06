using Autopilot.Core.Git;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class ImplementBranchStepTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly PipelineRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public ImplementBranchStepTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(_repo);
        _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            foreach (var f in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private async Task<GitClient> RepoWithBaseAsync(string baseName)
    {
        await GitAsync(_repo, "init", "-q", "-b", baseName);
        await GitAsync(_repo, "config", "user.email", "t@example.com");
        await GitAsync(_repo, "config", "user.name", "Test");
        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "a");
        await GitAsync(_repo, "add", "-A");
        await GitAsync(_repo, "commit", "-q", "-m", "start");
        return new GitClient(_repo);
    }

    private PipelineRun QualifiedRun(string taskId = "42")
    {
        var run = _store.Create(taskId, T0);
        _store.Transition(run.Id, RunState.Qualifying, T0.AddMinutes(1));
        return _store.Transition(run.Id, RunState.Qualified, T0.AddMinutes(2));
    }

    [Fact]
    public async Task Branch_is_cut_from_the_base_and_recorded_in_the_run()
    {
        var git = await RepoWithBaseAsync("release/1.0");
        var run = QualifiedRun();

        var result = await new ImplementBranchStep(git, _store, "release/1.0").RunAsync(run.Id, T0.AddMinutes(3), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("autopilot/42", result.Branch);
        Assert.Equal(RunState.Implementing, result.Run.State);
        Assert.Equal(await git.GetCommitAsync("release/1.0"), await git.GetCommitAsync("autopilot/42"));
        Assert.Equal("autopilot/42", new ImplementBranchStep(git, _store, "release/1.0").RecordedBranch(run.Id));
    }

    [Fact]
    public void Branch_name_is_deterministic_and_safe()
    {
        Assert.Equal(ImplementBranchStep.BranchNameFor("576"), ImplementBranchStep.BranchNameFor("576"));
        Assert.Equal("autopilot/a-b-c", ImplementBranchStep.BranchNameFor("a b/c"));
    }

    [Fact]
    public async Task Missing_base_fails_the_run_with_a_clear_error_and_creates_no_branch()
    {
        var git = await RepoWithBaseAsync("main");
        var run = QualifiedRun();

        var result = await new ImplementBranchStep(git, _store, "release/9.9").RunAsync(run.Id, T0.AddMinutes(3), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("release/9.9", result.Error);
        Assert.Equal(RunState.Failed, result.Run.State);
        Assert.False(await git.BranchExistsAsync("autopilot/42"));
    }

    [Fact]
    public async Task Existing_branch_that_contains_the_base_is_reused()
    {
        var git = await RepoWithBaseAsync("main");
        await git.CreateBranchAsync("autopilot/42", "main");
        var run = QualifiedRun();

        var result = await new ImplementBranchStep(git, _store, "main").RunAsync(run.Id, T0.AddMinutes(3), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(RunState.Implementing, result.Run.State);
    }

    [Fact]
    public async Task Existing_branch_that_does_not_contain_the_base_fails_the_run()
    {
        var git = await RepoWithBaseAsync("main");
        await GitAsync(_repo, "checkout", "-q", "--orphan", "autopilot/42");
        await GitAsync(_repo, "commit", "-q", "--allow-empty", "-m", "unrelated");
        await GitAsync(_repo, "checkout", "-q", "main");
        var run = QualifiedRun();

        var result = await new ImplementBranchStep(git, _store, "main").RunAsync(run.Id, T0.AddMinutes(3), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("already exists", result.Error);
        Assert.Equal(RunState.Failed, result.Run.State);
    }

    [Fact]
    public async Task Running_twice_records_the_branch_once()
    {
        var git = await RepoWithBaseAsync("main");
        var run = QualifiedRun();
        var step = new ImplementBranchStep(git, _store, "main");

        await step.RunAsync(run.Id, T0.AddMinutes(3), CancellationToken.None);
        var again = await step.RunAsync(run.Id, T0.AddMinutes(4), CancellationToken.None);

        Assert.True(again.Succeeded);
        Assert.Equal(1, _store.Events(run.Id).Count(e => e.ToState == RunState.Implementing));
    }

    [Fact]
    public async Task A_run_that_is_not_qualified_cannot_branch()
    {
        var git = await RepoWithBaseAsync("main");
        var run = _store.Create("42", T0);

        await Assert.ThrowsAsync<IllegalTransitionException>(() =>
            new ImplementBranchStep(git, _store, "main").RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None));
    }
}
