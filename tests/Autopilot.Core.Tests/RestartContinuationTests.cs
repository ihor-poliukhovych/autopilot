using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A restart of the pool goes on with the work of the stopped run: its edits, its finished steps, its agent session.</summary>
public sealed class RestartContinuationTests : IDisposable
{
    private const string Branch = "autopilot/001";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly List<AgentRunRequest> _requests = [];

    private string Root => Path.Combine(_dir, "repo");

    private string Worktrees => Path.Combine(_dir, "wt");

    private string RunFolder => ProjectPaths.RunFolder(Root, "001");

    private GitClient _git = null!;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 1; attempt <= 5 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 * attempt);
            }
        }
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    private sealed class Agent(Func<AgentRunRequest, AgentRunResult> respond) : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static AgentRunResult Answer(object structured) =>
        new(true, "done", JsonSerializer.SerializeToElement(structured), 3, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    private static AgentRunResult Implemented() => Answer(new { summary = "s", testsThatProveIt = new[] { "t" }, doubts = Array.Empty<string>() });

    private static AgentRunResult Approved() => Answer(new { verdict = "approve", findings = Array.Empty<string>() });

    private static AgentRunResult Failed(string error, int turns = 4) => new(false, string.Empty, null, turns, TokenUsage.Zero, TimeSpan.FromSeconds(1), null, error);

    private static void Edit(string worktree, string name = "a.txt", string text = "work")
    {
        Directory.CreateDirectory(Path.Combine(worktree, "src"));
        File.WriteAllText(Path.Combine(worktree, "src", name), text);
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, Root);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput.Trim();
    }

    private async Task InitAsync()
    {
        Directory.CreateDirectory(Path.Combine(Root, ".autopilot", "tasks"));
        _git = new GitClient(Root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "core.longpaths", "true"], ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(args);
        }

        File.WriteAllText(Path.Combine(Root, ".gitignore"), ".autopilot/out/\n");
        File.WriteAllText(Path.Combine(Root, ".autopilot", "tasks", "001-a.md"), "# A\nDo A.\n");
        await _git.CommitAllAsync(Root, "initial");
    }

    private static AutopilotConfig Config(bool resumeSession = true) => new()
    {
        WritablePaths = ["src/**"],
        Pool = new PoolConfig { Retry = new PoolRetryConfig { ResumeSession = resumeSession } },
    };

    /// <summary>A pipeline over the test repository; <paramref name="implement"/> and <paramref name="review"/> play the agents.</summary>
    private async Task<AutopilotPipeline> PipelineAsync(
        Func<AgentRunRequest, AgentRunResult> implement, Func<AgentRunRequest, AgentRunResult>? review = null,
        AutopilotConfig? config = null, object[]? slices = null, Func<GateInput, AutopilotConfig, GateDecision>? gate = null)
    {
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = Root,
            Config = config ?? Config(),
            WorkItems = new LocalWorkItemSource(Root),
            Runner = new Agent(request =>
            {
                if (request.Role == AgentRole.Triage)
                {
                    return Answer(slices is null
                        ? new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low" }
                        : (object)new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low", slices });
                }

                _requests.Add(request);
                return request.Role == AgentRole.Implementer ? implement(request) : (review?.Invoke(request) ?? Approved());
            }),
            Publisher = new LocalPublisher(Root),
            Git = _git,
            Facts = new PassingFacts(),
            WorktreeRoot = Worktrees,
            EvaluateGate = gate ?? ((_, _) => new GateDecision(GateOutcome.Passed, [])),
            RunSliceCommand = (_, _, _) => Task.FromResult(new SliceCommandResult(true, "ok")),
        });
        if (_requests.Count == 0)
        {
            await pipeline.TriageAsync("001", CancellationToken.None);
        }

        return pipeline;
    }

    /// <summary>What the pool does before it runs a task whose earlier run stopped.</summary>
    private Task<string?> ReleaseAsync() => new RunLeftovers(_git, "autopilot/", () => ["main"]).ReleaseAsync("001", CancellationToken.None);

    private IReadOnlyList<AgentRole> Roles() => [.. _requests.Select(r => r.Role)];

    private async Task InterruptDuringImplementerAsync()
    {
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            throw new OperationCanceledException();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_run_commits_the_unfinished_edits_and_removes_the_worktree()
    {
        await InitAsync();

        await InterruptDuringImplementerAsync();

        Assert.False(Directory.Exists(Path.Combine(Worktrees, "001")));
        Assert.Equal("work", await GitAsync("show", $"{Branch}:src/a.txt"));
        Assert.Equal("chore: save unfinished work", await GitAsync("log", "-1", "--format=%s", Branch));
    }

    [Fact]
    public async Task The_next_run_resumes_the_session_on_the_saved_edits()
    {
        await InitAsync();
        await InterruptDuringImplementerAsync();
        var first = Assert.Single(_requests);
        Assert.False(first.ResumeSession);
        Assert.True(Guid.TryParse(first.SessionId, out _));
        await ReleaseAsync();
        _requests.Clear();
        _requests.Add(first);

        var saw = false;
        var next = await PipelineAsync(r =>
        {
            saw = File.Exists(Path.Combine(r.WorkingDirectory, "src", "a.txt"));
            return Implemented();
        });
        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.True(saw);
        var resumed = _requests[1];
        Assert.True(resumed.ResumeSession);
        Assert.Equal(first.SessionId, resumed.SessionId);
        Assert.StartsWith("Your earlier run at this step was interrupted", resumed.Prompt, StringComparison.Ordinal);
        Assert.Contains("was interrupted before it finished", resumed.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("was not accepted", resumed.Prompt, StringComparison.Ordinal);
        Assert.Null(_requests.Single(r => r.Role == AgentRole.Reviewer).SessionId);
    }

    [Fact]
    public async Task A_killed_run_keeps_the_edits_of_its_worktree_even_with_a_stale_index_lock()
    {
        await InitAsync();
        var worktree = Path.Combine(Worktrees, "001");
        await _git.AddWorktreeAsync(worktree, Branch, "main");
        Edit(worktree);
        var gitDir = File.ReadAllText(Path.Combine(worktree, ".git"))["gitdir: ".Length..].Trim();
        File.WriteAllText(Path.Combine(gitDir, "index.lock"), string.Empty);

        var said = await ReleaseAsync();

        Assert.Contains($"as {Branch}-attempt-1 (with the edits it had not committed)", said, StringComparison.Ordinal);
        Assert.False(Directory.Exists(worktree));
        Assert.Equal("work", await GitAsync("show", $"{Branch}-attempt-1:src/a.txt"));
    }

    [Fact]
    public async Task A_merge_left_open_by_a_killed_run_is_aborted_before_the_edits_are_saved()
    {
        await InitAsync();
        var worktree = Path.Combine(Worktrees, "001");
        await _git.AddWorktreeAsync(worktree, Branch, "main");
        Edit(worktree, text: "task");
        await _git.CommitAllAsync(worktree, "task work");
        Edit(Root, text: "base");
        await _git.CommitAllAsync(Root, "base work");
        var (head, _) = await _git.StartMergeAsync(worktree, "main", "merge");
        Assert.Null(head);

        await ReleaseAsync();

        Assert.Equal("task", await GitAsync("show", $"{Branch}-attempt-1:src/a.txt"));
        Assert.Equal("task work", await GitAsync("log", "-1", "--format=%s", $"{Branch}-attempt-1"));
    }

    [Fact]
    public async Task A_failed_implementer_run_keeps_its_edits_and_its_session()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Failed("Claude Code reported an error: usage limit reached");
        });

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Equal("work", await GitAsync("show", $"{Branch}:src/a.txt"));
        Assert.Equal(_requests[0].SessionId, (await RunCheckpoint.LoadAsync(RunFolder))!.Session!.Id);
    }

    [Fact]
    public async Task A_run_stopped_after_the_review_starts_no_agent_again()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Implemented();
        });
        // Published, and the pool stops before the merge.
        Assert.Equal(ImplementOutcome.Published, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        await ReleaseAsync();
        _requests.Clear();

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_run_stopped_during_the_review_runs_only_the_reviewer_again()
    {
        await InitAsync();
        var stop = true;
        var pipeline = await PipelineAsync(
            r =>
            {
                Edit(r.WorkingDirectory);
                return Implemented();
            },
            _ => stop ? throw new OperationCanceledException() : Approved());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        await ReleaseAsync();
        _requests.Clear();
        stop = false;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal([AgentRole.Reviewer], Roles());
    }

    [Fact]
    public async Task After_a_rejection_the_next_attempt_runs_the_implementer_in_a_new_session()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(
            r =>
            {
                Edit(r.WorkingDirectory);
                return Implemented();
            },
            gate: (_, _) => new GateDecision(GateOutcome.Rejected, [new GateFinding("tests.failed", "A test fails.")]));
        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        Assert.Null(await RunCheckpoint.LoadAsync(RunFolder));
        var first = _requests[0].SessionId;
        await ReleaseAsync();
        _requests.Clear();

        await pipeline.ImplementAsync("001", CancellationToken.None);

        var retry = _requests[0];
        Assert.Equal(AgentRole.Implementer, retry.Role);
        Assert.False(retry.ResumeSession);
        Assert.NotEqual(first, retry.SessionId);
        Assert.Contains("was not accepted", retry.Prompt, StringComparison.Ordinal);
        Assert.Contains("A test fails.", retry.Prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("No conversation found with session ID: 1", true)]
    [InlineData("Claude Code was rate limited: rate_limit", false)]
    public async Task A_session_that_cannot_be_resumed_is_replaced_but_a_limit_keeps_it(string error, bool replaced)
    {
        await InitAsync();
        await InterruptDuringImplementerAsync();
        var first = _requests[0];
        await ReleaseAsync();
        var next = await PipelineAsync(r => r.ResumeSession ? Failed(error, turns: 0) : Implemented());

        var result = await next.ImplementAsync("001", CancellationToken.None);

        var runs = _requests.Where(r => r.Role == AgentRole.Implementer).Skip(1).ToList();
        Assert.Equal(replaced ? 2 : 1, runs.Count);
        Assert.Equal(replaced ? ImplementOutcome.Published : ImplementOutcome.Failed, result.Outcome);
        if (replaced)
        {
            Assert.False(runs[1].ResumeSession);
            Assert.NotEqual(first.SessionId, runs[1].SessionId);
            Assert.NotEqual(runs[0].RunDirectory, runs[1].RunDirectory);
        }
        else
        {
            Assert.Equal(first.SessionId, (await RunCheckpoint.LoadAsync(RunFolder))!.Session!.Id);
        }
    }

    [Fact]
    public async Task With_resume_switched_off_no_session_is_kept()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(
            r =>
            {
                Edit(r.WorkingDirectory);
                return Implemented();
            },
            config: Config(resumeSession: false));

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.All(_requests, r => Assert.Null(r.SessionId));
    }

    [Fact]
    public async Task A_changed_task_text_starts_a_new_session()
    {
        await InitAsync();
        await InterruptDuringImplementerAsync();
        await ReleaseAsync();
        File.AppendAllText(Path.Combine(Root, ".autopilot", "tasks", "001-a.md"), "Also B.\n");
        var next = await PipelineAsync(_ => Implemented());
        await next.TriageAsync("001", CancellationToken.None);

        await next.ImplementAsync("001", CancellationToken.None);

        Assert.False(_requests[1].ResumeSession);
    }

    [Fact]
    public async Task An_interrupted_slice_resumes_its_own_session_and_is_marked_done_without_new_edits()
    {
        await InitAsync();
        object[] slices = [new { title = "Add the first number end to end", description = "one" }, new { title = "Add the second number end to end", description = "two" }];
        var count = 0;
        var pipeline = await PipelineAsync(
            r =>
            {
                Edit(r.WorkingDirectory, $"{++count}.txt");
                return count == 2 ? throw new OperationCanceledException() : Implemented();
            },
            slices: slices);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        var interrupted = _requests[1];
        await ReleaseAsync();
        _requests.Add(interrupted);
        var before = _requests.Count;
        // The resumed agent finds its work complete in the saved commit and changes nothing.
        var next = await PipelineAsync(_ => Implemented(), slices: slices);

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var resumed = _requests[before];
        Assert.True(resumed.ResumeSession);
        Assert.Equal(interrupted.SessionId, resumed.SessionId);
        Assert.Contains("slice 2 of 2", resumed.Prompt, StringComparison.Ordinal);
        Assert.Single(_requests.Skip(before), r => r.Role == AgentRole.Implementer);
        Assert.Contains(AutopilotPipeline.SliceMarker("001", 2, 2), await GitAsync("log", "--format=%B", Branch), StringComparison.Ordinal);
    }

    private async Task<(IntegrationService Integration, AutopilotConfig Config, Ws Workspace)> IntegrationAsync(Func<string, CancellationToken, Task<(bool Ok, string Message)>> verify)
    {
        var config = new AutopilotConfig { Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true, Branch = "integration/x", Verify = IntegrationVerifyModes.Always } } };
        var workspace = new Ws(Path.Combine(_dir, "ws"));
        var integration = new IntegrationService(workspace, "demo", _git, config, Worktrees, verify);
        await integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        return (integration, config, workspace);
    }

    private async Task TaskBranchAsync()
    {
        var worktree = Path.Combine(Worktrees, "001");
        await _git.AddWorktreeAsync(worktree, Branch, "main");
        Edit(worktree);
        await _git.CommitAllAsync(worktree, "task work");
        await _git.RemoveWorktreeAsync(worktree);
    }

    [Fact]
    public async Task A_stop_during_the_check_after_a_merge_leaves_the_integration_branch_as_it_was()
    {
        await InitAsync();
        await TaskBranchAsync();
        var (integration, _, _) = await IntegrationAsync((_, _) => throw new OperationCanceledException());
        var before = await GitAsync("rev-parse", "integration/x");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => integration.MergeAsync("001", Branch, CancellationToken.None));

        Assert.Equal(before, await GitAsync("rev-parse", "integration/x"));
        Assert.Empty(integration.Info().Merges);
    }

    [Fact]
    public async Task While_the_check_runs_the_integration_branch_has_not_moved_yet_and_moves_after_it_passes()
    {
        await InitAsync();
        await TaskBranchAsync();
        string? during = null;
        var (integration, _, _) = await IntegrationAsync(async (_, _) =>
        {
            during = await GitAsync("rev-parse", "integration/x");
            return (true, string.Empty);
        });
        var before = await GitAsync("rev-parse", "integration/x");

        var result = await integration.MergeAsync("001", Branch, CancellationToken.None);

        Assert.True(result.Merged);
        Assert.Equal(before, during);
        Assert.Equal("chore: merge task 001", await GitAsync("log", "-1", "--format=%s", "integration/x"));
    }

    [Fact]
    public async Task A_task_whose_merge_landed_before_the_stop_is_done_without_an_agent()
    {
        await InitAsync();
        await TaskBranchAsync();
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var items = new LocalWorkItemSource(Root);
        var tasks = new PipelinePoolTasks(await PipelineAsync(_ => Implemented()), items, new TriageStore(Root), null, _git, config, integration);
        var checkpoint = new RunCheckpoint(TriageStore.TextHash((await items.GetAsync("001", CancellationToken.None))!))
        {
            GatedHead = await GitAsync("rev-parse", Branch),
        };
        await checkpoint.SaveAsync(RunFolder);
        Assert.Null(await tasks.FinishedEarlierAsync("001", CancellationToken.None));

        // The branch moved, and the pool was killed before it recorded the merge.
        await GitAsync("update-ref", "refs/heads/integration/x", await GitAsync("rev-parse", Branch));
        var result = await tasks.FinishedEarlierAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result?.Outcome);
        Assert.Equal("001", Assert.Single(integration.Info().Merges).WorkItemId);
        Assert.Null(await RunCheckpoint.LoadAsync(RunFolder));
    }

    private sealed class RecoveredTasks : IPoolTasks
    {
        public Task<ImplementResult?> FinishedEarlierAsync(string workItemId, CancellationToken ct) =>
            Task.FromResult<ImplementResult?>(new ImplementResult(workItemId, ImplementOutcome.Published, "Merged before the pool stopped.", "autopilot/" + workItemId));

        public Task<PoolTaskInfo?> DescribeAsync(string workItemId, CancellationToken ct) => Task.FromResult<PoolTaskInfo?>(null);
        public Task<PoolTriage> TriageStateAsync(string workItemId, CancellationToken ct) => Task.FromResult(new PoolTriage(PoolTriageState.AgentReady, "ok"));
        public Task AnswerAsync(string workItemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task<PoolTriage> RetriageAsync(string workItemId, CancellationToken ct) => TriageStateAsync(workItemId, ct);
        public Task PrepareRetryAsync(string workItemId, CancellationToken ct) => Task.CompletedTask;
        public Task<string> CreateBugAsync(string title, string body, CancellationToken ct) => Task.FromResult("#1");
        public Task<IntegrationResult?> IntegrateAsync(ImplementResult result, CancellationToken ct, Action? merging = null) => throw new InvalidOperationException("Already merged.");
    }

    [Fact]
    public async Task The_pool_counts_a_task_merged_before_the_stop_as_done()
    {
        var workspace = new Ws(Path.Combine(_dir, "ws"));
        var queue = new PoolService(workspace, "demo");
        queue.Add("001");
        var runner = new PoolRunner(queue, new RunStore(workspace, "demo"), new ProjectRunLock(workspace), "demo",
            (_, _) => throw new InvalidOperationException("No agent must run."),
            new PoolRunOptions { Tasks = new RecoveredTasks(), State = new PoolStateStore(workspace, "demo") });

        var result = await runner.RunAsync(null, Path.Combine(_dir, "report"), CancellationToken.None);

        Assert.Equal("001", Assert.Single(result.Done).WorkItemId);
        Assert.Empty(queue.List());
    }

    [Fact]
    public async Task A_cancelled_pool_waits_until_its_tasks_have_saved_their_work()
    {
        var workspace = new Ws(Path.Combine(_dir, "ws"));
        var queue = new PoolService(workspace, "demo");
        queue.Add("001");
        using var cancel = new CancellationTokenSource();
        var saved = false;
        var runner = new PoolRunner(queue, new RunStore(workspace, "demo"), new ProjectRunLock(workspace), "demo",
            async (_, ct) =>
            {
                await cancel.CancelAsync();
                await Task.Delay(500, CancellationToken.None);
                saved = true;
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(null, Path.Combine(_dir, "report"), cancel.Token));

        Assert.True(saved);
        Assert.Single(queue.List());
    }

    [Fact]
    public async Task Stopping_one_process_leaves_the_processes_it_started()
    {
        var start = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("powershell", ["-NoProfile", "-Command", "$p = Start-Process ping -ArgumentList '-n','60','127.0.0.1' -PassThru -WindowStyle Hidden; $p.Id; Start-Sleep 60"])
            : new System.Diagnostics.ProcessStartInfo("sh", ["-c", "sleep 60 >/dev/null 2>&1 & echo $!; wait"]);
        start.RedirectStandardOutput = true;
        start.CreateNoWindow = true;
        using var parent = System.Diagnostics.Process.Start(start)!;
        var childId = int.Parse((await parent.StandardOutput.ReadLineAsync())!);
        using var child = System.Diagnostics.Process.GetProcessById(childId);
        try
        {
            new SingleProcessKiller().Kill(parent.Id);
            await parent.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

            Assert.False(child.HasExited);
        }
        finally
        {
            ProcessRunner.Kill(child);
            ProcessRunner.Kill(parent);
        }
    }
}
