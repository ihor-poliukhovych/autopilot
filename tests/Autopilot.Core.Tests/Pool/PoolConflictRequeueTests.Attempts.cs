using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0310: a second look leaves a task under update alone, and an update without a result is counted.</summary>
public sealed partial class PoolConflictRequeueTests
{
    private async Task<(string Remote, string TaskHead, string MainHead, Autopilot.Core.Git.GitClient Git)> ConflictingPoolBranchAsync(bool codeConflict)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict);
        PoolHead(taskHead);
        return (remote, taskHead, mainHead, git);
    }

    private IReadOnlyList<string> CommentBodies() => [.. _tasks.Show(_task.Number)!.Comments.Select(c => c.Body)];

    [Fact]
    public async Task A_second_look_during_an_update_neither_rebuilds_the_task_nor_starts_a_second_agent_run()
    {
        var (_, _, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: true);
        var now = DateTimeOffset.UtcNow;
        var agent = 0;
        var looks = new List<IReadOnlyList<string>>();
        var queued = new List<int>();
        PoolConflictRequeue? requeue = null;
        requeue = RequeueWith(git, () => null, () => { agent++; return true; }, whileAgentRuns: async () =>
        {
            if (agent > 0)
            {
                return;
            }

            agent++;
            // The look of the intake run (no updater), even long after, and a second look that could update.
            looks.Add(await _requeue.RunAsync("intake", mainHead, now + TimeSpan.FromDays(1)));
            looks.Add(await requeue!.RunAsync("run2", mainHead, now));
            queued.Add(_pool.List().Count);
        });

        await requeue.RunAsync("run1", mainHead, now);

        Assert.All(looks, Assert.Empty);
        Assert.Equal([0], queued);
        Assert.Equal(2, agent); // the marker above and the one run of the first look
        Assert.Empty(_pool.List());
    }

    [Fact]
    public async Task After_a_stopped_pool_a_look_that_cannot_update_waits_for_a_bounded_time_and_then_queues_the_rebuild()
    {
        var (_, _, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: false);
        var now = DateTimeOffset.UtcNow;
        using var stop = new CancellationTokenSource();
        var requeue = RequeueWith(git, () => { stop.Cancel(); throw new OperationCanceledException(stop.Token); }, () => true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requeue.RunAsync("run1", mainHead, now, stop.Token));

        Assert.Empty(await _requeue.RunAsync("intake", mainHead, now + TimeSpan.FromMinutes(30)));
        Assert.Empty(_pool.List());
        Assert.Equal([_task.Id], await _requeue.RunAsync("intake", mainHead, now + TimeSpan.FromHours(3)));
    }

    [Fact]
    public async Task A_stop_is_no_failure_so_any_number_of_stopped_updates_is_tried_again()
    {
        var (remote, taskHead, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: false);
        var stops = 3;
        CancellationTokenSource? current = null;
        var requeue = RequeueWith(git, () =>
        {
            if (stops-- > 0)
            {
                current!.Cancel();
                // A stopped gate may also end as a result instead of an exception.
                return "stopped";
            }

            return null;
        }, () => true);

        for (var i = 0; i < 3; i++)
        {
            using var source = current = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow, source.Token));
        }

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Empty(CommentBodies());
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TaskCanceledException))] // a cancellation that is not the pool's stop, as an HTTP timeout throws it
    public async Task An_update_that_throws_is_commented_tried_a_limited_number_of_times_and_then_rebuilt(Type error)
    {
        var (_, _, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: true);
        var agent = 0;
        var requeue = RequeueWith(git, () => null, () => { agent++; throw (Exception)Activator.CreateInstance(error, "the runner broke")!; });
        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));
        Assert.Contains("attempt 1 of 2", Assert.Single(CommentBodies()), StringComparison.Ordinal);
        Assert.Contains("the runner broke", CommentBodies()[0], StringComparison.Ordinal);

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));
        _pool.Remove(_task.Id);
        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(2, agent);
        Assert.Contains(CommentBodies(), c => c.Contains("attempt 2 of 2", StringComparison.Ordinal) && c.Contains("rebuilt", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_that_never_gets_a_result_is_not_started_a_third_time(bool laterLookCanUpdate)
    {
        var (_, _, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: true);
        var file = Path.Combine(_workspace.ProjectFolder("shop"), "conflict-updates", $"{_task.Number}.json");
        var agent = 0;
        var leftByAKill = string.Empty;
        CancellationTokenSource? current = null;
        var requeue = RequeueWith(git, () => null, () =>
        {
            agent++;
            // What is on disk while the update runs is all that a killed process leaves behind.
            leftByAKill = File.ReadAllText(file);
            current!.Cancel();
            throw new OperationCanceledException(current.Token);
        });
        for (var i = 0; i < 2; i++)
        {
            using var source = current = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow, source.Token));
            // The stop took the start back; a kill would not have, so put the file of the running update there again.
            File.WriteAllText(file, leftByAKill);
        }

        var next = laterLookCanUpdate ? requeue : _requeue;
        Assert.Equal([_task.Id], await next.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(2, agent);
        Assert.Contains("started 2 times", Assert.Single(CommentBodies()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_claim_of_a_process_that_is_gone_does_not_hold_the_task_and_an_empty_attempt_file_reads()
    {
        var (remote, taskHead, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: false);
        using var gone = new Autopilot.Core.Pool.TaskRunLock(_workspace, currentPid: () => int.MaxValue)
            .Acquire("shop", ConflictRequeueStore.ClaimKey(_task.Id), "conflict look", reentrant: false);
        var folder = Path.Combine(_workspace.ProjectFolder("shop"), "conflict-updates");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"{_task.Number}.json"), "{}");

        Assert.Empty(await RequeueWith(git, () => null, () => true).RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_error_of_the_early_triage_check_fails_the_update_like_any_other_failure(bool database)
    {
        var (remote, taskHead, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: true);
        var agent = 0;
        var requeue = RequeueWith(git, () => null, () => { agent++; return true; }, fullGate: true, precheck: true,
            currentItem: () => throw (database ? new SqliteException("database is locked", 5) : new IOException("disk gone")));

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(0, agent);
        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains("could not be read before the update", Assert.Single(CommentBodies()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_existing_test_is_no_warning_of_a_conflict_update()
    {
        var (remote, taskHead, mainHead, git) = await ConflictingPoolBranchAsync(codeConflict: true);
        var log = new List<string>();
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, log: log,
            agentExtra: worktree => File.AppendAllText(Path.Combine(worktree, "tests", "KeepTests.cs"), "// a note\n"));

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.DoesNotContain(log, l => l.Contains("existingtest.unreported", StringComparison.Ordinal));
        Assert.DoesNotContain(CommentBodies(), c => c.Contains("existingtest.unreported", StringComparison.Ordinal));
    }

    private ConflictRequeueStore UnreadableAttemptStore()
    {
        var path = Path.Combine(_workspace.ProjectFolder("shop"), "conflict-updates", _task.Number + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        return new ConflictRequeueStore(_workspace, "shop", null, _ => throw new UnauthorizedAccessException("access denied"));
    }

    private IReadOnlyList<TaskSignal> Signals(string kind) =>
        [.. _events.OfKind(PoolRunEvent.TaskSignal).Select(TaskSignal.Parse).OfType<TaskSignal>().Where(s => s.Kind == kind)];

    [Fact]
    public async Task A_red_ci_is_still_sent_back_when_the_attempt_file_cannot_be_read()
    {
        _source.Mergeable = "CONFLICTING";
        RedCheck(HeadA);
        _pushed.Record(_task.Id, "autopilot/1", HeadA, DateTimeOffset.UtcNow);
        var requeue = RequeueWithUpdater(PrecheckUpdater(_ => "stale"), UnreadableAttemptStore());

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", HeadB, DateTimeOffset.UtcNow));

        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.Single(Signals(TaskSignalKinds.CiFailure));
        Assert.Empty(Signals(TaskSignalKinds.PrConflict));
    }

    [Fact]
    public async Task A_person_gets_one_signal_after_a_fixed_number_of_unreadable_looks_and_not_again()
    {
        _source.Mergeable = "CONFLICTING";
        PoolHead(HeadA);
        var requeue = RequeueWithUpdater(PrecheckUpdater(_ => "stale"), UnreadableAttemptStore());

        for (var look = 1; look <= PoolConflictRequeue.UnreadableLooksBeforeSignal + 2; look++)
        {
            Assert.Empty(await requeue.RunAsync("run1", HeadB, DateTimeOffset.UtcNow));
            Assert.Equal(look >= PoolConflictRequeue.UnreadableLooksBeforeSignal ? 1 : 0, Signals(TaskSignalKinds.PrConflict).Count);
        }

        var facts = string.Join(' ', Signals(TaskSignalKinds.PrConflict)[0].Facts);
        Assert.Contains($"{_task.Number}.json", facts, StringComparison.Ordinal);
        Assert.Contains("a person must fix or remove", facts, StringComparison.Ordinal);
        Assert.Empty(_pool.List());
    }

    [Fact]
    public async Task A_write_error_of_the_attempt_file_holds_only_its_own_task()
    {
        var second = AddSecondConflictingTask();
        // A folder where the temporary file goes: writing it is refused.
        var blocked = Path.Combine(_workspace.ProjectFolder("shop"), "conflict-updates", _task.Number + ".json.tmp");
        Directory.CreateDirectory(blocked);
        var log = new List<string>();
        var requeue = RequeueWithUpdater(PrecheckUpdater(id => id == _task.Id ? null : "stale"), log: log.Add);

        Assert.Equal([second.Id], await requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));

        Assert.Contains(log, l => l.Contains(_task.Id, StringComparison.Ordinal) && l.Contains("could not be written", StringComparison.Ordinal));
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id);
    }

    [Fact]
    public async Task A_refused_removal_of_the_temporary_worktree_after_the_push_is_no_failed_update()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var calls = new List<string>();
        var config = new AutopilotConfig { Gate = new GateConfig { GeneratedPaths = ["gen/**"], RequireTestChange = false }, Commands = new CommandsConfig { Regenerate = ["regen"] }, WritablePaths = ["src/**", "tests/**", "gen/**"] };
        var updater = new PublishedBranchUpdater(git, config, Path.Combine(_temp, "wt"), (_, _, _, _, _) => Task.FromResult(new PublishedGateResult(null, [])),
            null, (_, dir, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(dir, "gen", "index.txt"), "regenerated\n");
                return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
            }, _pushed, (_, _) => { calls.Add("claim"); return Task.FromResult(true); }, (_, _, _, _) => { calls.Add("off"); return Task.FromResult<string?>(null); },
            removeWorktree: (_, _) => throw new UnauthorizedAccessException("access denied"));

        var result = await updater.UpdateAsync(_task.Id, "autopilot/1");

        Assert.True(result.Updated, result.Detail);
        Assert.Equal(["claim", "off"], calls);
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Empty(CommentBodies());
        Assert.NotNull(mainHead);
    }

    [Fact]
    public void The_claim_of_a_look_is_active_work_and_is_named_as_such()
    {
        using var claim = new ConflictRequeueStore(_workspace, "shop").TryClaim(_task.Id);

        Assert.Null(new ConflictRequeueStore(_workspace, "shop").TryClaim(_task.Id));
        Assert.StartsWith($"a conflicting pull request of task {_task.Id} is being handled",
            Autopilot.Core.Workspace.ProjectActivity.ActiveWork(_workspace, "shop"), StringComparison.Ordinal);
    }
}
