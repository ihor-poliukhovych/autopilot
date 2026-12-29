using Autopilot.Core.Config;
using Autopilot.TestSupport;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0227: a published task whose pull request conflicts with main goes back in the pool once per main head; a clean one is left alone.</summary>
public sealed partial class PoolConflictRequeueTests : IDisposable
{
    private const string HeadA = "aaaaaaaaaaaa1111111111111111111111111111";
    private const string HeadB = "bbbbbbbbbbbb2222222222222222222222222222";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly PoolService _pool;
    private readonly PoolRunEventStore _events;
    private readonly PoolConflictRequeue _requeue;
    private readonly FakePullRequests _source = new();
    private readonly LocalTask _task;

    public PoolConflictRequeueTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _pool = new PoolService(_workspace, "shop");
        _events = new PoolRunEventStore(_workspace, "shop");
        var runs = new RunStore(_workspace, "shop");
        _task = _tasks.Add("Add the thing");
        runs.Record(new ImplementResult(_task.Id, ImplementOutcome.Published, "ok", $"autopilot/{_task.Number}", null, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        _pushed = new PushedHeadStore(_workspace, "shop");
        _requeue = new PoolConflictRequeue(_tasks, runs, new PoolStateStore(_workspace, "shop"), _pool, _events,
            new ConflictRequeueStore(_workspace, "shop"), _source, "main", null, null, RunFolder, _pushed);
    }

    private readonly PushedHeadStore _pushed;

    /// <summary>The pull request's head is a commit the pool pushed (ADR 0269).</summary>
    private void PoolHead(string sha)
    {
        _source.HeadSha = sha;
        _pushed.Record(_task.Id, "autopilot/1", sha, DateTimeOffset.UtcNow);
    }

    private readonly CancellationTokenSource _stop = new();
    private Task? _poolRun;

    public void Dispose()
    {
        // Stop the pool and wait for it to end before the database folder goes: a still-running pass keeps autopilot.db open.
        _stop.Cancel();
        try
        {
            _poolRun?.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // A failed or cancelled run is reported by the test itself.
        }

        _stop.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            // Git writes its objects read-only.
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakePullRequests : ITaskPullRequestSource
    {
        public string? Mergeable { get; set; }

        public string State { get; set; } = "OPEN";

        public string? Failure { get; set; }

        public string? HeadSha { get; set; }

        public List<TaskPullRequestCheck> Checks { get; } = [];

        public bool AutoMergeOn { get; set; }

        /// <summary>The pull requests to list instead of the one of the task.</summary>
        public List<TaskPullRequest>? Listed { get; set; }

        /// <summary>What happens while the listing runs, for example a publish.</summary>
        public Action? WhileListing { get; set; }

        public int Listings { get; private set; }

        public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct)
        {
            // As gh: a cancelled call does not answer.
            ct.ThrowIfCancellationRequested();
            Listings++;
            WhileListing?.Invoke();
            return Task.FromResult(Failure is not null ? TaskPullRequestListing.Failed(Failure)
                : new TaskPullRequestListing(Listed?.ToList() ?? [new TaskPullRequest("#1 Add the thing", "https://github.com/acme/shop/pull/7", State, Head: "autopilot/1", Mergeable: Mergeable,
                    HeadSha: HeadSha, Checks: [.. Checks], AutoMergeOn: AutoMergeOn)], null));
        }

        public Task<string?> FailureLogAsync(TaskPullRequestCheck check, CancellationToken ct) => Task.FromResult<string?>(
            "test\tRun tests\t2026-12-19T10:00:00.0000000Z   Failed Shop.Tests.OrderTests.Totals_add_up [12 ms]\n"
            + "test\tRun tests\t2026-12-19T10:00:00.0000001Z   Error Message:\n"
            + "test\tRun tests\t2026-12-19T10:00:00.0000002Z    Assert.Equal() Failure: expected 3, actual 4\n");
    }

    private string RunFolder(string id) => Path.Combine(_temp, "runs", id);

    private void RedCheck(string headSha)
    {
        _source.HeadSha = headSha;
        _source.Checks.Clear();
        _source.Checks.Add(new TaskPullRequestCheck("lint", "SUCCESS"));
        _source.Checks.Add(new TaskPullRequestCheck("test (ubuntu)", "FAILURE", "https://github.com/acme/shop/actions/runs/99/job/1"));
    }

    private PoolMergedPullRequests Merged() => new(_tasks, new RunStore(_workspace, "shop"), _pool, null,
        new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop")), _source, "main",
        (released, ct) => new MergedTaskCloser(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), _pool,
            new Autopilot.Core.Git.GitClient(_temp), "main").CloseAsync(released, ct));

    private async Task<(Task<PoolRunResult> Run, List<string> Starts)> StartPoolAsync(bool concurrencyBusy = false, Func<Task>? whileBusy = null)
    {
        var starts = new List<string>();
        var merged = Merged();
        var release = new TaskCompletionSource();
        if (concurrencyBusy)
        {
            _pool.Add("busy");
        }

        var run = new PoolRunner(_pool, new RunStore(_workspace, "shop"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "shop",
            async (id, _) =>
            {
                lock (starts)
                {
                    starts.Add(id);
                }

                if (id == "busy")
                {
                    await release.Task;
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                MergedCheckInterval = TimeSpan.Zero,
                MergedCheck = (ids, autoOnly, token) => merged.RunAsync(ids, autoOnly, token),
                State = new PoolStateStore(_workspace, "shop"),
            }).RunAsync(null, Path.Combine(_temp, "report"), _stop.Token);
        _poolRun = run;
        if (concurrencyBusy)
        {
            await Autopilot.TestSupport.Wait.UntilAsync(() => { lock (starts) { return starts.Contains("busy"); } }, "the busy task to start");
            _pool.Add(_task.Id);
            await Autopilot.TestSupport.Wait.UntilAsync(() => _pool.List().All(e => e.WorkItemId != _task.Id), "the merged task to leave the queue");
            if (whileBusy is not null)
            {
                await whileBusy();
            }

            release.SetResult();
        }

        return (run, starts);
    }

    [Fact]
    public async Task A_merged_auto_merge_pull_request_closes_a_queued_task_even_when_every_slot_is_busy()
    {
        _source.State = "MERGED";
        new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop")).Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "no risk path"));

        var (run, starts) = await StartPoolAsync(concurrencyBusy: true, whileBusy: async () =>
        {
            // Put back with a newer time while the run is alive: it is closed again and never started.
            // Wait for the pool's pass to finish (closed, history written, out of the queue) before touching the task: closing
            // marks the task before it leaves the queue, and a put-back in between would be undone by that pass.
            int Closings() => _tasks.Show(_task.Number)!.History.Count(h => h.Summary == "Merged by auto-merge (#7)");
            bool PassDone(int closings) => _tasks.Get(_task.Number)!.Closed && Closings() == closings && _pool.List().All(e => e.WorkItemId != _task.Id);
            await Autopilot.TestSupport.Wait.UntilAsync(() => PassDone(1), "the merged task to be closed");
            _tasks.Reopen(_task.Number);
            _pool.Add(_task.Id);
            await Autopilot.TestSupport.Wait.UntilAsync(() => PassDone(2), "the put-back merged task to be closed again");
        });
        await run;

        Assert.DoesNotContain(_task.Id, starts);
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.True(_tasks.Get(_task.Number)!.Closed);
        Assert.Contains(_tasks.Show(_task.Number)!.History, h => h.Summary == "Merged by auto-merge (#7)");
    }

    [Fact]
    public async Task A_task_put_back_while_its_merged_pull_request_is_being_closed_stays_queued_for_the_next_pass()
    {
        _source.State = "MERGED";
        _pool.Add(_task.Id);
        var closer = new MergedTaskCloser(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), _pool,
            new Autopilot.Core.Git.GitClient(_temp), "main");
        var merged = new PoolMergedPullRequests(_tasks, new RunStore(_workspace, "shop"), _pool, null,
            new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop")), _source, "main",
            async (released, ct) =>
            {
                var count = await closer.CloseAsync(released, ct);
                _tasks.Reopen(_task.Number);
                _pool.Add(_task.Id);
                return count;
            });

        Assert.Equal([_task.Id], await merged.RunAsync([_task.Id], autoMergeOnly: false));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
    }

    [Fact]
    public async Task A_merged_pull_request_of_a_task_without_auto_merge_is_closed_before_it_starts_with_the_released_path()
    {
        _source.State = "MERGED";
        _pool.Add(_task.Id);

        var (run, starts) = await StartPoolAsync();
        await run;

        Assert.Empty(starts);
        Assert.True(_tasks.Get(_task.Number)!.Closed);
        Assert.Contains(_tasks.Show(_task.Number)!.History, h => h.Summary.Contains("pull/7", StringComparison.Ordinal));
        Assert.DoesNotContain(_tasks.Show(_task.Number)!.History, h => h.Summary.StartsWith("Merged by auto-merge", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OPEN", null)]
    [InlineData("MERGED", "gh is not available")]
    public async Task An_open_pull_request_or_a_failed_lookup_leaves_the_task_queued_and_it_starts(string state, string? failure)
    {
        _source.State = state;
        _source.Failure = failure;
        _pool.Add(_task.Id);

        var (run, starts) = await StartPoolAsync();
        await run;

        Assert.Equal([_task.Id], starts);
        Assert.False(_tasks.Get(_task.Number)!.Closed);
    }

    // Task 1160: a task that runs again (an earlier run passed the gate) whose pull request is merged meanwhile is stopped.
    [Theory]
    [InlineData("MERGED", null, true)]
    [InlineData("OPEN", null, false)]
    [InlineData("MERGED", "gh is not available", false)]
    public async Task A_running_task_whose_pull_request_is_merged_is_stopped_closed_and_its_slot_freed(string state, string? failure, bool stopped)
    {
        _source.State = "OPEN";
        _pool.Add(_task.Id);
        var merged = Merged();
        var started = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var cancelled = false;
        var run = new PoolRunner(_pool, new RunStore(_workspace, "shop"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "shop",
            async (id, token) =>
            {
                started.TrySetResult();
                try
                {
                    await finish.Task.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                MergedCheckInterval = TimeSpan.Zero,
                RunningMergedCheck = (ids, token) => merged.RunRunningAsync(ids, token),
                State = new PoolStateStore(_workspace, "shop"),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        await started.Task;
        _source.State = state;
        _source.Failure = failure;
        if (stopped)
        {
            await run;
        }
        else
        {
            await Task.Delay(300); // pause-allowed: proves a running task is NOT stopped, so no event exists to wait for
            Assert.False(cancelled);
            finish.SetResult();
            await run;
        }

        Assert.Equal(stopped, cancelled);
        Assert.Equal(stopped, _tasks.Get(_task.Number)!.Closed);
        Assert.Equal(stopped, _tasks.Show(_task.Number)!.History.Any(h => h.Summary == "Merged (#7) while it ran"));
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id && stopped);
        Assert.DoesNotContain(new PoolStateStore(_workspace, "shop").Slots(), s => s.State == "running");
    }

    [Fact]
    public async Task A_running_task_that_was_never_published_is_not_looked_up()
    {
        _source.State = "MERGED";
        var other = _tasks.Add("Never published");
        var found = await Merged().RunRunningAsync([other.Id]);

        Assert.Empty(found);
        Assert.False(_tasks.Get(other.Number)!.Closed);
    }

    [Fact]
    public async Task A_conflicting_pull_request_puts_the_task_back_once_per_main_head()
    {
        _source.Mergeable = "CONFLICTING";
        PoolHead("p001");
        var now = DateTimeOffset.UtcNow;

        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadA, now));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Equal(TaskSignalKinds.PrConflict, signal.Kind);
        Assert.Contains("pull/7", signal.Summary, StringComparison.Ordinal);

        // The same main head: not queued again, even after the task left the pool.
        _pool.Remove(_task.Id);
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, now));
        Assert.Empty(_pool.List());

        // A new main head queues it once more.
        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadB, now));
    }

    // ADR 0269: a head the pool did not push, or no record at all (a pull request from before the record), is a person's commits.
    [Theory]
    [InlineData("f0e1d2c3")]
    [InlineData(null)]
    public async Task A_head_the_pool_did_not_push_is_left_alone_and_the_inbox_gets_a_signal_once_per_main_head(string? head)
    {
        _source.Mergeable = "CONFLICTING";
        _source.HeadSha = head;
        if (head is not null)
        {
            _pushed.Record(_task.Id, "autopilot/1", "p001", DateTimeOffset.UtcNow);
        }

        var now = DateTimeOffset.UtcNow;
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, now));

        Assert.Empty(_pool.List());
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Equal(TaskSignalKinds.PrConflict, signal.Kind);
        Assert.Contains("conflicts with main", string.Join(' ', signal.Facts), StringComparison.Ordinal);
        Assert.Contains("did not push", string.Join(' ', signal.Facts), StringComparison.Ordinal);
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, now));
        Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
    }

    [Fact]
    public async Task A_task_a_person_took_out_of_the_pool_is_not_put_back_until_a_person_adds_it_again()
    {
        _source.Mergeable = "CONFLICTING";
        PoolHead("p001");
        _pushed.MarkRemovedByPerson(_task.Id);

        Assert.Empty(await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));
        Assert.Empty(_pool.List());

        _pushed.ClearRemoved(_task.Id);
        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadB, DateTimeOffset.UtcNow));
    }

    // ADR 0241: a fake remote (a bare repository), a clone with the task branch pushed, and a main that moved after it.
    private async Task<(Autopilot.Core.Git.GitClient Git, string Remote, string Local, string TaskHead, string MainHead)> RemoteWithConflictAsync(bool codeConflict, bool baseOnlyChange = false)
    {
        var remote = Path.Combine(_temp, "remote.git");
        var local = Path.Combine(_temp, "local");
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(local);
        async Task<string> G(string dir, params string[] args)
        {
            var r = await Autopilot.Core.Process.ProcessRunner.RunAsync("git", args, dir);
            Assert.True(r.Succeeded, r.Output);
            return r.StandardOutput.Trim();
        }

        void Put(string path, string text)
        {
            var file = Path.Combine(local, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        await G(remote, "init", "--bare", "--quiet", "-b", "main");
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "user.name", "Tests"], ["config", "user.email", "t@localhost"], ["remote", "add", "origin", remote] })
        {
            await G(local, args);
        }

        Put("gen/index.txt", "base\n");
        Put("src/a.txt", "base\n");
        Put("tests/KeepTests.cs", "[Fact] public void Keeps() { Assert.True(true); }\n");
        await G(local, "add", "-A");
        await G(local, "commit", "--quiet", "-m", "initial");
        await G(local, "push", "--quiet", "origin", "main");
        await G(local, "checkout", "--quiet", "-b", "autopilot/1");
        Put("gen/index.txt", "task\n");
        Put("src/b.txt", "task\n");
        if (codeConflict)
        {
            Put("src/a.txt", "task\n");
        }

        await G(local, "add", "-A");
        await G(local, "commit", "--quiet", "-m", "task");
        await G(local, "push", "--quiet", "origin", "autopilot/1");
        var taskHead = await G(local, "rev-parse", "HEAD");
        await G(local, "checkout", "--quiet", "main");
        Put("gen/index.txt", "main\n");
        if (codeConflict)
        {
            Put("src/a.txt", "main\n");
        }

        if (baseOnlyChange)
        {
            // A path the task may not write, changed on the base only.
            Put("docs/base-only.txt", "main\n");
        }

        await G(local, "add", "-A");
        await G(local, "commit", "--quiet", "-m", "main moves");
        await G(local, "push", "--quiet", "origin", "main");
        return (new Autopilot.Core.Git.GitClient(local), remote, local, taskHead, await G(local, "rev-parse", "HEAD"));
    }

    /// <summary>The facts of a gate that built and tested fine; the changes are the real ones of git.</summary>
    private sealed class ChangesOnlyFacts(Autopilot.Core.Git.GitClient git) : Autopilot.Core.Facts.IGateFactsCollector
    {
        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            new(await git.GetChangesAsync(baseCommit, headCommit, ct), new TestFacts(true, true, 1, 1, 0, "fake"), evidence);
    }

    /// <summary>Facts whose first <paramref name="cutOffs"/> test runs were cut off, and that name flaky tests when asked.</summary>
    private sealed class ScriptedFacts(Autopilot.Core.Git.GitClient git, int cutOffs, string[]? flaky = null) : Autopilot.Core.Facts.IGateFactsCollector
    {
        public int Calls { get; private set; }

        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            Calls++;
            return new(await git.GetChangesAsync(baseCommit, headCommit, ct),
                new TestFacts(true, true, 1, 1, 0, "fake") { TestsCutOff = Calls <= cutOffs, FlakyTests = flaky ?? [] }, evidence);
        }
    }

    private PoolConflictRequeue RequeueWith(Autopilot.Core.Git.GitClient git, Func<string?> gate, Func<bool> agent, Func<bool>? claim = null,
        bool fullGate = false, Action<string>? agentExtra = null, PublishedAutoMergeOff? autoMergeOff = null,
        TriageResult? triage = null, bool storeTriage = true, int? maxFiles = null, Func<Task>? whileAgentRuns = null,
        Autopilot.Core.Facts.IGateFactsCollector? facts = null, bool precheck = false, Func<Task<WorkItem?>>? currentItem = null, List<string>? log = null)
    {
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { GeneratedPaths = ["gen/**"], RequireTestChange = false, ConfiguredMaxFilesChanged = maxFiles },
            Commands = new CommandsConfig { Regenerate = ["regen"] },
            WritablePaths = ["src/**", "tests/**", "gen/**"],
        };
        var triages = new Autopilot.Core.Local.TriageStore(Path.Combine(_temp, "project"));
        var item = new WorkItem(_task.Id, _task.Title, string.Empty, []);
        if (storeTriage)
        {
            triages.SaveAsync(item, triage ?? ReadyTriage(), default).GetAwaiter().GetResult();
        }

        var mergeGate = new PublishedMergeGate(git, config, facts ?? new ChangesOnlyFacts(git), triages,
            async (_, _) => currentItem is null ? item : await currentItem());
        PublishedBranchGate branchGate = fullGate
            ? mergeGate.JudgeAsync
            : (_, _, _, _, _) => Task.FromResult(new PublishedGateResult(gate(), []));
        var updater = new PublishedBranchUpdater(git, config, Path.Combine(_temp, "wt"), branchGate,
            async (_, worktree, files, _) =>
            {
                File.WriteAllText(Path.Combine(worktree, "src", "a.txt"), "resolved\n");
                agentExtra?.Invoke(worktree);
                if (whileAgentRuns is not null)
                {
                    await whileAgentRuns();
                }

                return agent();
            },
            (_, dir, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(dir, "gen", "index.txt"), "regenerated\n");
                return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
            }, _pushed,
            claim is null ? null : (_, _) => Task.FromResult(claim()), autoMergeOff,
            precheck ? mergeGate.CheckTriageAsync : null, log is null ? null : log.Add);
        return new PoolConflictRequeue(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), _pool, _events,
            new ConflictRequeueStore(_workspace, "shop"), _source, "main", config, updater, RunFolder, _pushed);
    }

    private static TriageResult ReadyTriage(params string[] slices) =>
        new(TriageLabel.AgentReady, "ready", [], RiskLevel.Low) { Slices = [.. slices.Select(s => new TriageSlice(s, s))] };

    [Fact]
    public async Task Without_the_claim_of_the_task_source_nothing_is_pushed_or_rebuilt_and_the_next_look_tries_again()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(false);
        PoolHead(taskHead);
        var held = false;
        var requeue = RequeueWith(git, () => null, () => true, () => held);

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));
        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Empty(_pool.List());

        held = true;
        await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow);
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
    }

    private static async Task<string> RemoteGitAsync(string remote, params string[] args)
    {
        var r = await Autopilot.Core.Process.ProcessRunner.RunAsync("git", args, remote);
        return r.Output.Trim();
    }

    [Theory]
    [InlineData(false, 0, "regenerated")]
    [InlineData(true, 1, "resolved")]
    public async Task A_conflicting_published_branch_is_updated_in_place_and_an_agent_runs_only_for_a_code_conflict(bool codeConflict, int agentRuns, string sourceText)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict);
        PoolHead(taskHead);
        var agent = 0;
        var gates = 0;
        var requeue = RequeueWith(git, () => { gates++; return null; }, () => { agent++; return true; });

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(agentRuns, agent);
        Assert.Equal(1, gates);
        Assert.Empty(_pool.List());
        Assert.Equal("autopilot/1\nmain", string.Join("\n", (await RemoteGitAsync(remote, "for-each-ref", "--format=%(refname:short)", "refs/heads")).ReplaceLineEndings("\n").Split('\n').Order()));
        // A fast-forward of the same branch (no force), holding main's head and the resolved files.
        Assert.Equal(0, (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["merge-base", "--is-ancestor", mainHead, "autopilot/1"], remote)).ExitCode);
        Assert.Equal(0, (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["merge-base", "--is-ancestor", taskHead, "autopilot/1"], remote)).ExitCode);
        // The pushed commit is recorded as the pool's own, so the next look still counts the branch as the pool's.
        Assert.True(_pushed.WasPushed(_task.Id, "autopilot/1", await RemoteGitAsync(remote, "rev-parse", "autopilot/1")));
        Assert.Equal("regenerated", await RemoteGitAsync(remote, "show", "autopilot/1:gen/index.txt"));
        Assert.Equal(codeConflict ? sourceText : "base", await RemoteGitAsync(remote, "show", "autopilot/1:src/a.txt"));
    }

    [Fact]
    public async Task A_red_gate_after_the_merge_pushes_nothing_and_the_task_goes_back_in_the_pool()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var requeue = RequeueWith(git, () => "the tests failed", () => true);

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        // The reason the update in place failed is in the task history before the rebuild.
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("the gate failed after the merge: the tests failed", StringComparison.Ordinal));
        Assert.False(_pushed.WasPushed(_task.Id, "autopilot/1", mainHead));
        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
    }

    [Fact]
    public async Task A_gate_that_is_cut_off_pushes_nothing_and_the_task_is_commented_and_put_back_as_for_any_red_gate()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var requeue = RequeueWith(git, () => throw Autopilot.Core.Facts.GateTimedOutException.CutOff("log"), () => true);

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("the gate failed after the merge: the gate could not finish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pool_stopped_during_the_gate_of_an_update_leaves_the_head_unrecorded_so_the_next_look_tries_again()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var stopped = true;
        using var poolStop = new CancellationTokenSource();
        var requeue = RequeueWith(git, () => { if (stopped) { poolStop.Cancel(); throw new OperationCanceledException(poolStop.Token); } return null; }, () => true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow, poolStop.Token));
        Assert.Null(new ConflictRequeueStore(_workspace, "shop").LastHead(_task.Id));
        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));

        stopped = false;
        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Equal(mainHead, new ConflictRequeueStore(_workspace, "shop").LastHead(_task.Id));
    }

    /// <summary>A second published task with a conflicting pull request, listed after the first one.</summary>
    private LocalTask AddSecondConflictingTask()
    {
        var second = _tasks.Add("Add the other thing");
        new RunStore(_workspace, "shop").Record(new ImplementResult(second.Id, ImplementOutcome.Published, "ok", $"autopilot/{second.Number}", null, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        _pushed.Record(second.Id, $"autopilot/{second.Number}", "p002", DateTimeOffset.UtcNow);
        _pushed.Record(_task.Id, "autopilot/1", "p001", DateTimeOffset.UtcNow);
        _source.Listed =
        [
            new TaskPullRequest("#1 Add the thing", "https://github.com/acme/shop/pull/7", "OPEN", Head: "autopilot/1", Mergeable: "CONFLICTING", HeadSha: "p001"),
            new TaskPullRequest($"#{second.Number} Add the other thing", "https://github.com/acme/shop/pull/8", "OPEN", Head: $"autopilot/{second.Number}", Mergeable: "CONFLICTING", HeadSha: "p002"),
        ];
        return second;
    }

    private PoolConflictRequeue RequeueWithUpdater(PublishedBranchUpdater? updater, ConflictRequeueStore? store = null, Action<string>? log = null) =>
        new(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), _pool, _events,
            store ?? new ConflictRequeueStore(_workspace, "shop"), _source, "main", null, updater, RunFolder, _pushed, log);

    private PublishedBranchUpdater PrecheckUpdater(Func<string, string?> precheck, PushedHeadStore? pushed = null) =>
        new(new Autopilot.Core.Git.GitClient(Path.Combine(_temp, "none")), new AutopilotConfig(), Path.Combine(_temp, "wt"),
            (_, _, _, _, _) => Task.FromResult(new PublishedGateResult(null, [])), null, null, pushed, null, null,
            (id, _) => Task.FromResult(precheck(id)));

    [Fact]
    public async Task A_cancellation_that_is_not_a_stop_of_the_pool_is_a_failed_update_and_the_look_goes_on()
    {
        var second = AddSecondConflictingTask();
        var updater = PrecheckUpdater(id => id == _task.Id ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout") : "stale");
        var requeue = RequeueWithUpdater(updater);

        Assert.Equal([second.Id], await requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));

        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("HttpClient.Timeout", StringComparison.Ordinal) && c.Body.Contains("It is tried again", StringComparison.Ordinal));
        Assert.Contains(_tasks.Show(second.Number)!.Comments, c => c.Body.Contains("the gate would refuse the update", StringComparison.Ordinal));
        Assert.Contains(_pool.List(), e => e.WorkItemId == second.Id);
    }

    [Fact]
    public async Task A_cancelled_pool_token_still_stops_the_look()
    {
        var second = AddSecondConflictingTask();
        using var stop = new CancellationTokenSource();
        // The stop arrives during the update, and what the update throws does not name the pool's token.
        var requeue = RequeueWithUpdater(PrecheckUpdater(_ => { stop.Cancel(); throw new OperationCanceledException(); }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow, stop.Token));

        // The pool's own stop is no failure: the start is taken back and nothing is said.
        var store = new ConflictRequeueStore(_workspace, "shop");
        var started = new[] { _task.Number, second.Number }.Select(store.Attempt).Where(a => a is not null).ToList();
        Assert.Equal(0, Assert.Single(started)!.Tries);
        Assert.Empty(_tasks.Show(_task.Number)!.Comments);
        Assert.Empty(_tasks.Show(second.Number)!.Comments);
        Assert.Empty(_pool.List());
    }

    /// <summary>Makes the next <paramref name="times"/> inserts of a pushed head fail in the database.</summary>
    private void FailPushedHeadStore(int times)
    {
        using var connection = _workspace.Open();
        using var command = connection.CreateCommand();
        // RAISE(FAIL) keeps what the trigger did before it, so the count goes down with each failure.
        command.CommandText = "CREATE TABLE test_failures (n INTEGER); INSERT INTO test_failures VALUES (" + times.ToString(System.Globalization.CultureInfo.InvariantCulture) + "); "
            + "CREATE TRIGGER test_fail_pushed_head BEFORE INSERT ON pool_pushed_heads WHEN (SELECT n FROM test_failures) > 0 "
            + "BEGIN UPDATE test_failures SET n = n - 1; SELECT RAISE(FAIL, 'disk full'); END;";
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task A_failed_store_of_the_pushed_head_is_said_as_such_and_tried_once_more(int failures, bool stored)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        FailPushedHeadStore(failures);
        var config = new AutopilotConfig { Gate = new GateConfig { GeneratedPaths = ["gen/**"], RequireTestChange = false }, Commands = new CommandsConfig { Regenerate = ["regen"] }, WritablePaths = ["src/**", "tests/**", "gen/**"] };
        var updater = new PublishedBranchUpdater(git, config, Path.Combine(_temp, "wt"), (_, _, _, _, _) => Task.FromResult(new PublishedGateResult(null, [])),
            (_, _, _, _) => Task.FromResult(true),
            (_, dir, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(dir, "gen", "index.txt"), "regenerated\n");
                return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
            }, _pushed);
        var requeue = new PoolConflictRequeue(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), _pool, _events,
            new ConflictRequeueStore(_workspace, "shop"), _source, "main", config, updater, RunFolder, _pushed);

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        var pushedHead = await RemoteGitAsync(remote, "rev-parse", "autopilot/1");
        Assert.NotEqual(taskHead, pushedHead);
        var comment = Assert.Single(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("storing its head failed", StringComparison.Ordinal)).Body;
        Assert.Contains("was pushed", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be updated", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("tried again", comment, StringComparison.Ordinal);
        Assert.Contains(stored ? "stored on a second try" : "may take the commits for a person's", comment, StringComparison.Ordinal);
        Assert.Empty(_pool.List());
        Assert.Equal(stored, _pushed.WasPushed(_task.Id, "autopilot/1", pushedHead));
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task An_attempt_file_that_cannot_be_read_stops_only_that_task_and_is_logged(Type error)
    {
        var second = AddSecondConflictingTask();
        var log = new List<string>();
        var store = new ConflictRequeueStore(_workspace, "shop", null, _ =>
            throw (Exception)Activator.CreateInstance(error, "access denied")!);
        // The attempt file exists only for the first task; the second has none and is not read.
        var path = Path.Combine(_workspace.ProjectFolder("shop"), "conflict-updates", _task.Number + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        var requeue = RequeueWithUpdater(PrecheckUpdater(_ => "stale"), store, log.Add);

        Assert.Equal([second.Id], await requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));

        Assert.Contains(log, l => l.Contains(_task.Id, StringComparison.Ordinal) && l.Contains("access denied", StringComparison.Ordinal));
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.Contains(_pool.List(), e => e.WorkItemId == second.Id);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task A_cut_off_test_run_in_the_gate_of_an_update_is_tried_once_more_and_only_a_second_one_fails_it(int cutOffs, bool pushed)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var facts = new ScriptedFacts(git, cutOffs);
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, facts: facts);

        Assert.Equal(pushed ? [] : [_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(2, facts.Calls);
        Assert.Equal(pushed, await RemoteGitAsync(remote, "rev-parse", "autopilot/1") != taskHead);
        Assert.Equal(!pushed, _tasks.Show(_task.Number)!.Comments.Any(c => c.Body.Contains("the gate could not finish", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_warnings_of_the_gate_are_logged_and_in_the_task_comment_of_an_update_that_was_pushed()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var log = new List<string>();
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, facts: new ScriptedFacts(git, 0, ["Shop.Tests.Flaky_one"]), log: log);

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        var comment = Assert.Single(_tasks.Show(_task.Number)!.Comments).Body;
        Assert.Contains("updated in place", comment, StringComparison.Ordinal);
        Assert.Contains("Gate warnings", comment, StringComparison.Ordinal);
        Assert.Contains("Shop.Tests.Flaky_one", comment, StringComparison.Ordinal);
        Assert.Contains(log, l => l.Contains("gate warning", StringComparison.Ordinal) && l.Contains("Shop.Tests.Flaky_one", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_or_stale_triage_result_refuses_the_update_before_the_paid_agent_run(bool stale)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: true);
        PoolHead(taskHead);
        var agent = 0;
        var requeue = RequeueWith(git, () => null, () => { agent++; return true; }, fullGate: true, precheck: true, storeTriage: stale,
            currentItem: stale ? () => Task.FromResult<WorkItem?>(new WorkItem(_task.Id, _task.Title, "The text was edited after triage.", [])) : null);

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(0, agent);
        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("[evidence.triage]", StringComparison.Ordinal)
            && c.Body.Contains(stale ? "changed since it was triaged" : "cannot be read", StringComparison.OrdinalIgnoreCase));
    }

    // ADR 0301
    [Fact]
    public async Task A_conflict_run_that_deletes_a_test_and_edits_a_file_outside_the_paths_pushes_nothing_and_names_the_rules()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: true);
        PoolHead(taskHead);
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, agentExtra: worktree =>
        {
            File.Delete(Path.Combine(worktree, "tests", "KeepTests.cs"));
            Directory.CreateDirectory(Path.Combine(worktree, "docs"));
            File.WriteAllText(Path.Combine(worktree, "docs", "unrelated.txt"), "changed by the agent\n");
        });

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        var comment = Assert.Single(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("could not be updated in place", StringComparison.Ordinal)).Body;
        Assert.Contains("[tests.deleted]", comment, StringComparison.Ordinal);
        Assert.Contains("[paths.allowed]", comment, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task The_full_gate_counts_only_the_tasks_own_change_so_a_base_only_file_is_no_finding(bool codeConflict, int agentRuns)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict, baseOnlyChange: true);
        PoolHead(taskHead);
        var agent = 0;
        var requeue = RequeueWith(git, () => null, () => { agent++; return true; }, fullGate: true);

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(agentRuns, agent);
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Equal("main", await RemoteGitAsync(remote, "show", "autopilot/1:docs/base-only.txt"));
    }

    [Fact]
    public async Task A_commit_fetched_to_the_base_while_the_agent_runs_is_not_counted_as_reverted_by_the_task()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, local, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: true);
        PoolHead(taskHead);
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, whileAgentRuns: async () =>
        {
            // Another person's commit on main; the push also moves origin/main of the clone, as a fetch does.
            Directory.CreateDirectory(Path.Combine(local, "docs"));
            File.WriteAllText(Path.Combine(local, "docs", "later.txt"), "later\n");
            await RemoteGitAsync(local, "add", "-A");
            await RemoteGitAsync(local, "commit", "--quiet", "-m", "main moves again");
            await RemoteGitAsync(local, "push", "--quiet", "origin", "main");
        });

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.NotEqual(mainHead, await RemoteGitAsync(remote, "rev-parse", "main"));
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.DoesNotContain(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("could not be updated in place", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, true)]
    public async Task The_full_gate_gives_a_task_with_slices_the_size_limits_of_its_slices(int slices, bool pushed)
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: true);
        PoolHead(taskHead);
        // The task changes two source files and one file is the limit of one piece.
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, maxFiles: 1,
            triage: ReadyTriage([.. Enumerable.Range(1, slices).Select(n => $"slice {n}")]));

        await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow);

        Assert.Equal(pushed, await RemoteGitAsync(remote, "rev-parse", "autopilot/1") != taskHead);
        Assert.Equal(!pushed, _tasks.Show(_task.Number)!.Comments.Any(c => c.Body.Contains("[scope.files]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Without_a_stored_triage_result_nothing_is_pushed_and_the_reason_says_so()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, storeTriage: false);

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("triage result of task", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_conflict_run_that_changes_an_assertion_of_an_existing_test_pushes_nothing()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: true);
        PoolHead(taskHead);
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, agentExtra: worktree =>
            File.WriteAllText(Path.Combine(worktree, "tests", "KeepTests.cs"), "[Fact] public void Keeps() { Assert.True(1 > 0); }\n"));

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("[existingtest.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_conflict_run_that_writes_a_possible_secret_pushes_nothing()
    {
        _source.Mergeable = "CONFLICTING";
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: true);
        PoolHead(taskHead);
        // A made-up key, joined here so that this file holds no line that looks like one.
        var requeue = RequeueWith(git, () => null, () => true, fullGate: true, agentExtra: worktree =>
            File.WriteAllText(Path.Combine(worktree, "src", "a.txt"), "var k = \"AKIA" + "ABCDEFGHIJKLMNOP\";\n"));

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("[security.secret]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Auto_merge_is_switched_off_and_the_person_told_before_the_conflict_update_is_pushed(bool codeConflict)
    {
        _source.Mergeable = "CONFLICTING";
        _source.AutoMergeOn = true;
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict);
        PoolHead(taskHead);
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop"));
        store.Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on", taskHead));
        var headWhenSwitchedOff = new List<string>();
        var guard = new PoolAutoMergeGuard(_tasks, new RunStore(_workspace, "shop"), _events, store, _source, "main", (_, _) =>
        {
            headWhenSwitchedOff.Add(File.ReadAllText(Path.Combine(remote, "refs", "heads", "autopilot", "1")).Trim());
            return Task.FromResult<string?>(null);
        });
        var requeue = RequeueWith(git, () => null, () => true,
            autoMergeOff: (id, branch, agentRan, token) => guard.SwitchOffBeforePushAsync("run1", id, branch, agentRan, DateTimeOffset.UtcNow, token));

        Assert.Empty(await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        // The switch-off came while the remote branch still had the old head, and the new head is pushed after it.
        Assert.Equal([taskHead], headWhenSwitchedOff);
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.False(store.Get(_task.Id)!.On);
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Equal(codeConflict, signal.Summary.Contains("an agent resolved a code conflict", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_is_pushed_when_auto_merge_cannot_be_switched_off_before_the_push()
    {
        _source.Mergeable = "CONFLICTING";
        _source.AutoMergeOn = true;
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        PoolHead(taskHead);
        var (guard, _, _) = Guard("permission denied");
        var requeue = RequeueWith(git, () => null, () => true,
            autoMergeOff: (id, branch, agentRan, token) => guard.SwitchOffBeforePushAsync("run1", id, branch, agentRan, DateTimeOffset.UtcNow, token));

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        Assert.Equal(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("auto-merge could not be switched off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_look_after_the_work_runs_although_the_pool_was_stopped_right_after_a_push()
    {
        var (guard, store, disabled) = Guard();
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadA;
        using var stop = new CancellationTokenSource();

        // The work pushes a new head and the pool is stopped: the token of the work is cancelled before the last look.
        await guard.RunAroundAsync("run1", () => DateTimeOffset.UtcNow, _ =>
        {
            _source.HeadSha = HeadB;
            stop.Cancel();
            return Task.CompletedTask;
        }, stop.Token);

        Assert.Equal(["https://github.com/acme/shop/pull/7"], disabled);
        Assert.False(store.Get(_task.Id)!.On);
    }

    // ADR 0251
    [Fact]
    public async Task A_failed_check_puts_the_task_back_with_the_failing_tests_for_a_run_in_the_same_branch_once_per_head()
    {
        RedCheck("c0ffee1");
        var now = DateTimeOffset.UtcNow;

        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadA, now));

        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
        var request = CiRework.Read(RunFolder(_task.Id))!;
        Assert.Equal("autopilot/1", request.Branch);
        Assert.Contains("Shop.Tests.OrderTests.Totals_add_up", request.Instruction, StringComparison.Ordinal);
        Assert.Contains("expected 3, actual 4", request.Instruction, StringComparison.Ordinal);
        Assert.Contains("test (ubuntu)", request.Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("lint", request.Instruction, StringComparison.Ordinal);
        Assert.Contains(_tasks.Show(_task.Number)!.Comments, c => c.Body.Contains("Totals_add_up", StringComparison.Ordinal));
        Assert.Equal(TaskSignalKinds.CiFailure, Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue)).Kind);

        // The same red head is not sent back again; a new head is.
        _pool.Remove(_task.Id);
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, now));
        RedCheck("c0ffee2");
        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadA, now));
    }

    // Task 1294: a person's fix moves the head while the task waits for its CI rework.
    private async Task<PoolCiReworkCheck> SentBackForRedAsync()
    {
        RedCheck("c0ffee1");
        await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow);
        return new PoolCiReworkCheck(_tasks, _pool, _source, "main", RunFolder);
    }

    [Fact]
    public async Task A_moved_head_with_green_or_running_checks_skips_the_rework_and_keeps_the_published_run()
    {
        var check = await SentBackForRedAsync();
        _source.HeadSha = "c0ffee2";
        _source.Checks.Clear();
        _source.Checks.Add(new TaskPullRequestCheck("test (ubuntu)", string.Empty));

        Assert.True(await check.SkipAsync(_task.Id, CancellationToken.None));

        Assert.Null(CiRework.Read(RunFolder(_task.Id)));
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.Contains(_tasks.Show(_task.Number)!.History, h => h.Summary.Contains("moved from c0ffee1 to c0ffee2", StringComparison.Ordinal));
        Assert.Equal("passed", new RunStore(_workspace, "shop").LastRuns()[_task.Id].GateVerdict, ignoreCase: true);
    }

    [Fact]
    public async Task A_moved_head_with_failed_checks_writes_the_note_again_for_the_new_head()
    {
        var check = await SentBackForRedAsync();
        _source.Checks[1] = new TaskPullRequestCheck("integration", "FAILURE", "https://github.com/acme/shop/actions/runs/100/job/2");
        _source.HeadSha = "c0ffee2";

        Assert.False(await check.SkipAsync(_task.Id, CancellationToken.None));

        Assert.Equal("c0ffee2", CiRework.LastHead(RunFolder(_task.Id)));
        var request = CiRework.Read(RunFolder(_task.Id))!;
        Assert.Contains("integration", request.Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("test (ubuntu)", request.Instruction, StringComparison.Ordinal);
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
    }

    [Fact]
    public async Task An_unchanged_head_or_an_unreadable_pull_request_leaves_the_rework_as_it_is()
    {
        var check = await SentBackForRedAsync();
        var stored = CiRework.Read(RunFolder(_task.Id))!;

        Assert.False(await check.SkipAsync(_task.Id, CancellationToken.None));
        Assert.Equal(stored, CiRework.Read(RunFolder(_task.Id)));

        _source.HeadSha = "c0ffee2";
        _source.Checks.Clear();
        _source.Failure = "gh is not available";
        Assert.False(await check.SkipAsync(_task.Id, CancellationToken.None));

        _source.Failure = null;
        _source.Listed = [];
        Assert.False(await check.SkipAsync(_task.Id, CancellationToken.None));
        Assert.Equal(stored, CiRework.Read(RunFolder(_task.Id)));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
    }

    // Task 1304: a person restarts the failed check on the same commit.
    [Theory]
    [InlineData("")]
    [InlineData("SUCCESS")]
    public async Task A_restarted_check_that_runs_or_is_green_on_the_same_head_skips_the_rework(string conclusion)
    {
        var check = await SentBackForRedAsync();
        _source.Checks[1] = new TaskPullRequestCheck("test (ubuntu)", conclusion, "https://github.com/acme/shop/actions/runs/99/job/5");

        Assert.True(await check.SkipAsync(_task.Id, CancellationToken.None));

        Assert.Null(CiRework.Read(RunFolder(_task.Id)));
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.Contains(_tasks.Show(_task.Number)!.History, h => h.Summary.Contains("green or running again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restarted_check_that_failed_again_sends_the_task_back_once_more_but_the_same_run_does_not()
    {
        var check = await SentBackForRedAsync();

        // The same failed run again: nothing new.
        _pool.Remove(_task.Id);
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));

        // A restart on the same head failed: another check run, so the task goes back with a new note.
        _source.Checks[1] = new TaskPullRequestCheck("test (ubuntu)", "FAILURE", "https://github.com/acme/shop/actions/runs/99/job/6");
        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);

        // The look before the run keeps the rework: a sent-back check is failed by a new run.
        Assert.False(await check.SkipAsync(_task.Id, CancellationToken.None));
        Assert.Contains("job/6", CiRework.LastChecks(RunFolder(_task.Id))!.Single().Url, StringComparison.Ordinal);
        Assert.Equal(2, _tasks.Show(_task.Number)!.Comments.Count(c => c.Body.Contains("Totals_add_up", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_unreadable_pull_request_with_a_restarted_check_changes_nothing()
    {
        var check = await SentBackForRedAsync();
        var stored = CiRework.Read(RunFolder(_task.Id))!;
        _source.Checks[1] = new TaskPullRequestCheck("test (ubuntu)", string.Empty, "https://github.com/acme/shop/actions/runs/99/job/5");
        _source.Failure = "gh is not available";

        Assert.False(await check.SkipAsync(_task.Id, CancellationToken.None));

        Assert.Equal(stored, CiRework.Read(RunFolder(_task.Id)));
        Assert.Equal("c0ffee1", CiRework.LastHead(RunFolder(_task.Id)));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SUCCESS")]
    [InlineData("SKIPPED")]
    [InlineData("CANCELLED")]
    public async Task A_pending_green_or_missing_ci_does_not_send_the_task_back(string conclusion)
    {
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));
        _source.HeadSha = "c0ffee1";
        _source.Checks.Add(new TaskPullRequestCheck("test", conclusion));

        Assert.Empty(await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));
        Assert.Empty(_pool.List());
    }

    [Fact]
    public async Task A_hot_file_merge_does_not_clear_a_red_pull_request_and_the_failures_send_the_task_back()
    {
        _source.Mergeable = "CONFLICTING";
        RedCheck("c0ffee1");
        var (git, remote, _, taskHead, mainHead) = await RemoteWithConflictAsync(codeConflict: false);
        _pushed.Record(_task.Id, "autopilot/1", "c0ffee1", DateTimeOffset.UtcNow);
        var requeue = RequeueWith(git, () => null, () => true);

        Assert.Equal([_task.Id], await requeue.RunAsync("run1", mainHead, DateTimeOffset.UtcNow));

        // Main was merged into the branch and pushed, and the task still goes back with the CI failures for a run in that branch.
        Assert.Equal(0, (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["merge-base", "--is-ancestor", mainHead, "autopilot/1"], remote)).ExitCode);
        Assert.NotEqual(taskHead, await RemoteGitAsync(remote, "rev-parse", "autopilot/1"));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.Contains("Totals_add_up", CiRework.Read(RunFolder(_task.Id))!.Instruction, StringComparison.Ordinal);
        Assert.Equal([TaskSignalKinds.CiFailure], TaskSignal.Since(_events, DateTimeOffset.MinValue).Select(s => s.Kind));
    }

    [Theory]
    [InlineData("MERGEABLE")]
    [InlineData("UNKNOWN")]
    [InlineData(null)]
    public async Task A_pull_request_that_merges_cleanly_or_is_not_known_yet_is_left_alone(string? mergeable)
    {
        _source.Mergeable = mergeable;

        Assert.Empty(await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));
        Assert.Empty(_pool.List());
        Assert.Empty(TaskSignal.Since(_events, DateTimeOffset.MinValue));
    }

    private (PoolAutoMergeGuard Guard, Autopilot.Core.PullRequests.AutoMergeStore Store, List<string> Disabled) Guard(string? disableFailure = null)
    {
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop"));
        store.Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on", HeadA));
        var disabled = new List<string>();
        var guard = new PoolAutoMergeGuard(_tasks, new RunStore(_workspace, "shop"), _events, store, _source, "main",
            (url, ct) => { ct.ThrowIfCancellationRequested(); disabled.Add(url); return Task.FromResult(disableFailure); });
        return (guard, store, disabled);
    }

    [Fact]
    public async Task Auto_merge_is_switched_off_and_a_person_told_when_the_head_is_not_the_judged_commit()
    {
        var (guard, store, disabled) = Guard();
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;

        Assert.Equal([_task.Id], await guard.RunAsync("run1", DateTimeOffset.UtcNow));

        Assert.Equal(["https://github.com/acme/shop/pull/7"], disabled);
        Assert.False(store.Get(_task.Id)!.On);
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Equal(TaskSignalKinds.AutoMergeHeadMoved, signal.Kind);
        Assert.Contains(HeadA[..12], signal.Summary, StringComparison.Ordinal);
        Assert.Contains(HeadB[..12], signal.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_merge_stays_on_when_the_head_is_still_the_judged_commit()
    {
        var (guard, store, disabled) = Guard();
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadA;

        Assert.Empty(await guard.RunAsync("run1", DateTimeOffset.UtcNow));

        Assert.Empty(disabled);
        Assert.True(store.Get(_task.Id)!.On);
        Assert.Empty(TaskSignal.Since(_events, DateTimeOffset.MinValue));
    }

    [Fact]
    public async Task A_failed_switch_off_is_not_treated_as_off_and_the_signal_says_so()
    {
        var (guard, store, _) = Guard("permission denied");
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;

        Assert.Empty(await guard.RunAsync("run1", DateTimeOffset.UtcNow));

        Assert.True(store.Get(_task.Id)!.On);
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Contains("switching it off failed (permission denied)", signal.Summary, StringComparison.Ordinal);
    }

    private static TaskPullRequest Pull(int number, string head, string? sha = HeadB, bool fork = false, bool autoMerge = true, string title = "#1 Add the thing") =>
        new(title, $"https://github.com/acme/shop/pull/{number}", "OPEN", Head: head, FromFork: fork, HeadSha: sha, AutoMergeOn: autoMerge);

    private static string Url(int number) => $"https://github.com/acme/shop/pull/{number}";

    private (PoolAutoMergeGuard Guard, Autopilot.Core.PullRequests.AutoMergeStore Store, List<string> Disabled) Guard(Func<string, string?> disable, string? judged = HeadA)
    {
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop"));
        store.Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on", judged));
        var disabled = new List<string>();
        var guard = new PoolAutoMergeGuard(_tasks, new RunStore(_workspace, "shop"), _events, store, _source, "main",
            (url, _) => { disabled.Add(url); return Task.FromResult(disable(url)); });
        return (guard, store, disabled);
    }

    [Fact]
    public async Task The_watch_goes_on_until_no_pull_request_of_the_task_has_auto_merge_on()
    {
        var (guard, store, disabled) = Guard(url => url == Url(7) ? "permission denied" : null);
        _source.Listed = [Pull(7, "autopilot/1"), Pull(8, "autopilot/1")];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);
        Assert.True(store.Get(_task.Id)!.On);

        _source.Listed = [Pull(7, "autopilot/1"), Pull(8, "autopilot/1", autoMerge: false)];
        disabled.Clear();
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal([Url(7)], disabled);
    }

    [Fact]
    public async Task Only_pull_requests_of_the_own_repository_that_belong_to_the_task_are_touched()
    {
        var (guard, _, disabled) = Guard(_ => null);
        new RunStore(_workspace, "shop").Record(new ImplementResult(_task.Id, ImplementOutcome.Published, "ok", "autopilot/1", Url(9), new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        _source.Listed =
        [
            Pull(5, "someone/own-work"),
            Pull(6, "autopilot/1", fork: true),
            Pull(9, "renamed-branch", title: "Another title"),
            Pull(10, "autopilot/1", title: "Another title"),
        ];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal([Url(9), Url(10)], disabled);
    }

    [Fact]
    public async Task A_publish_during_the_listing_is_not_undone_or_overwritten()
    {
        var (guard, store, disabled) = Guard(_ => null);
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;
        var published = new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on again", HeadB);
        _source.WhileListing = () => store.Set(_task.Id, published);

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Empty(disabled);
        Assert.Equal(published, store.Get(_task.Id));
    }

    [Fact]
    public async Task A_publish_while_auto_merge_is_switched_off_is_not_overwritten()
    {
        var published = new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on again", HeadB);
        Autopilot.Core.PullRequests.AutoMergeStore? decisions = null;
        var (guard, store, _) = Guard(_ => { decisions!.Set(_task.Id, published); return null; });
        decisions = store;
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal(published, store.Get(_task.Id));
    }

    [Fact]
    public async Task A_failed_switch_off_is_said_once_per_head_on_the_task_and_in_the_signals_and_the_decision_says_it_too()
    {
        var (guard, store, disabled) = Guard(_ => "permission denied");
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal(2, disabled.Count);
        Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Contains("still ON", Assert.Single(_tasks.Show(_task.Number)!.Comments).Body, StringComparison.Ordinal);
        Assert.Contains("still ON", store.Get(_task.Id)!.Reason, StringComparison.Ordinal);

        _source.HeadSha = "cccccccccccc3333333333333333333333333333";
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal(2, TaskSignal.Since(_events, DateTimeOffset.MinValue).Count);
        Assert.Equal(2, _tasks.Show(_task.Number)!.Comments.Count);
    }

    [Fact]
    public async Task A_stored_decision_without_a_judged_commit_is_unknown_and_auto_merge_is_switched_off()
    {
        var (guard, store, disabled) = Guard(_ => null, judged: null);
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadA;

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal([Url(7)], disabled);
        Assert.False(store.Get(_task.Id)!.On);
        Assert.Contains("no judged commit", Assert.Single(_tasks.Show(_task.Number)!.Comments).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_closed_task_with_a_stored_decision_causes_no_listing()
    {
        var (guard, _, _) = Guard(_ => null);
        _tasks.Close(_task.Number);

        Assert.Empty(await guard.RunAsync("run1", DateTimeOffset.UtcNow));

        Assert.Equal(0, _source.Listings);
    }

    [Fact]
    public async Task Auto_merge_a_person_turned_on_is_not_switched_off_because_of_an_out_of_date_decision()
    {
        var (guard, store, disabled) = Guard(_ => null);
        _source.AutoMergeOn = false;
        _source.HeadSha = HeadB;

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);
        Assert.False(store.Get(_task.Id)!.On);

        _source.AutoMergeOn = true;
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Empty(disabled);
        Assert.Empty(TaskSignal.Since(_events, DateTimeOffset.MinValue));
    }

    [Theory]
    [InlineData("MERGED")]
    [InlineData("CLOSED")]
    public async Task A_pull_request_that_ended_after_a_failed_switch_off_is_reported_and_shows_in_the_signals(string state)
    {
        var (guard, store, _) = Guard(_ => "permission denied");
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);
        Assert.True(store.Get(_task.Id)!.SwitchOffFailed);

        _source.Listed = [new TaskPullRequest("#1 Add the thing", Url(7), state, Head: "autopilot/1", HeadSha: HeadB, AutoMergeOn: false)];
        // The pool's merged-pull-request check closes the task before the guard's next look.
        _tasks.Close(_task.Number);
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.False(store.Get(_task.Id)!.On);
        var signal = TaskSignal.Since(_events, DateTimeOffset.MinValue).Single(s => s.Kind == TaskSignalKinds.AutoMergeNotSwitchedOff);
        Assert.Contains(state == "MERGED" ? "merged without anyone deciding" : "is now closed", signal.Summary, StringComparison.Ordinal);
    }

    private static TaskPullRequest Ended(int number, string state, string? sha = HeadB) =>
        new("#1 Add the thing", Url(number), state, Head: "autopilot/1", HeadSha: sha);

    private async Task<(PoolAutoMergeGuard Guard, Autopilot.Core.PullRequests.AutoMergeStore Store, List<string> Disabled)> FailedSwitchOffOfSevenAsync()
    {
        var made = Guard(_ => "permission denied");
        _source.Listed = [Pull(7, "autopilot/1")];
        await made.Guard.RunAsync("run1", DateTimeOffset.UtcNow);
        Assert.True(made.Store.Get(_task.Id)!.SwitchOffFailed);
        return made;
    }

    private IEnumerable<TaskSignal> Reports() =>
        TaskSignal.Since(_events, DateTimeOffset.MinValue).Where(s => s.Kind == TaskSignalKinds.AutoMergeNotSwitchedOff);

    [Fact]
    public async Task The_report_of_an_ended_pull_request_has_its_own_title_and_does_not_say_auto_merge_is_off_or_still_on()
    {
        var (guard, _, _) = await FailedSwitchOffOfSevenAsync();
        _source.Listed = [Ended(7, "MERGED")];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        var report = Assert.Single(Reports());
        Assert.Equal("switching auto-merge off failed and the pull request is no longer open, check what was merged", TaskSignalKinds.Words(report.Kind));
        Assert.DoesNotContain("still ON", report.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("tries again", report.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("was switched off", report.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CLOSED", false)]
    [InlineData("OPEN", false)]
    [InlineData("OPEN", true)]
    public async Task A_merged_pull_request_is_reported_although_a_newer_one_is_listed_first(string newer, bool newerHasAutoMerge)
    {
        var (guard, _, _) = await FailedSwitchOffOfSevenAsync();
        _source.Listed = [Ended(8, newer, HeadA) with { AutoMergeOn = newerHasAutoMerge }, Ended(7, "MERGED")];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Contains(Url(7) + " is now merged", Assert.Single(Reports()).Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_merged_pull_request_that_can_be_meant_is_reported()
    {
        var (guard, store, _) = await FailedSwitchOffOfSevenAsync();
        // A record from before the numbers were stored (ADR 0311) does not say which pull request the failure was about.
        store.Set(_task.Id, store.Get(_task.Id)! with { FailedPullRequests = null });
        _source.Listed = [Ended(9, "CLOSED"), Ended(8, "MERGED"), Ended(7, "MERGED")];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        var summary = Assert.Single(Reports()).Summary;
        Assert.Contains(Url(7) + " is now merged", summary, StringComparison.Ordinal);
        Assert.Contains(Url(8) + " is now merged", summary, StringComparison.Ordinal);
        Assert.DoesNotContain(Url(9), summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_closed_task_whose_pull_request_left_the_listing_is_ended_after_a_day_with_a_report()
    {
        var (guard, store, _) = await FailedSwitchOffOfSevenAsync();
        _tasks.Close(_task.Number);
        _source.Listed = [];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddHours(1));
        Assert.True(store.Get(_task.Id)!.On);
        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddHours(25));

        Assert.False(store.Get(_task.Id)!.On);
        Assert.Contains("no longer in the listing", Assert.Single(Reports()).Summary, StringComparison.Ordinal);
        var listings = _source.Listings;
        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddHours(26));
        Assert.Equal(listings, _source.Listings);
    }

    [Fact]
    public async Task A_merged_pull_request_and_another_one_switched_off_in_one_look_are_both_reported_and_dismissed_apart()
    {
        var (guard, store, _) = Guard(url => url == Url(7) ? "permission denied" : null);
        _source.Listed = [Pull(7, "autopilot/1")];
        await guard.RunAsync("run1", DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.True(store.Get(_task.Id)!.SwitchOffFailed);
        _source.Listed = [Ended(7, "MERGED"), Pull(8, "autopilot/1")];

        var look = DateTimeOffset.UtcNow;
        await guard.RunAsync("run1", look);

        var signals = TaskSignal.Since(_events, DateTimeOffset.MinValue).Where(s => s.At > look.AddMinutes(-1)).ToList();
        Assert.Equal([TaskSignalKinds.AutoMergeNotSwitchedOff, TaskSignalKinds.AutoMergeHeadMoved], signals.Select(s => s.Kind));
        Assert.Equal(2, TaskSignalInbox.Newest(signals, []).Count);
        var dismissed = new[] { new Autopilot.Core.Workspace.InboxSignalDismissal(_task.Id, TaskSignalKinds.AutoMergeHeadMoved, signals[1].Head ?? string.Empty, look) };
        Assert.Equal(TaskSignalKinds.AutoMergeNotSwitchedOff, Assert.Single(TaskSignalInbox.Newest(signals, dismissed)).Kind);
    }

    [Fact]
    public async Task The_end_of_a_failed_switch_off_names_only_the_pull_request_it_was_about()
    {
        var (guard, store, _) = Guard(_ => "permission denied");
        _source.Listed = [Ended(7, "MERGED"), Pull(8, "autopilot/1")];
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);
        Assert.Equal("8", store.Get(_task.Id)!.FailedPullRequests);

        // A person switched auto-merge off by hand on the newer pull request; the older one was merged under its own decision.
        _source.Listed = [Ended(7, "MERGED"), Pull(8, "autopilot/1", autoMerge: false)];
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Empty(Reports());
        Assert.False(store.Get(_task.Id)!.On);

        // When the pull request of the failure is the merged one, only it is named.
        store.Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "failed", HeadA, SwitchOffFailed: true, FailedPullRequests: "8"));
        _source.Listed = [Ended(7, "MERGED"), Ended(8, "MERGED")];
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        var summary = Assert.Single(Reports()).Summary;
        Assert.Contains(Url(8) + " is now merged", summary, StringComparison.Ordinal);
        Assert.DoesNotContain(Url(7), summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_publish_that_starts_after_the_listing_and_is_stopped_before_it_stores_stays_watched()
    {
        var (guard, store, disabled) = Guard(_ => null);
        var now = DateTimeOffset.UtcNow;
        var stopped = new TaskCompletionSource<Autopilot.Core.PullRequests.AutoMergeDecision>();
        Task<PublishResult>? publish = null;
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;
        _source.WhileListing = () => publish ??= PublishAsync(now, () => stopped.Task);

        // The old auto-merge is switched off; the publish then switches it on again and is stopped before it stores.
        await guard.RunAsync("run1", now);
        stopped.SetException(new InvalidOperationException("the pool was stopped"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publish!);

        Assert.Equal([Url(7)], disabled);
        Assert.True(store.Get(_task.Id)!.On);

        // A later push that nobody judged is switched off too.
        _source.HeadSha = "cccccccccccc3333333333333333333333333333";
        await guard.RunAsync("run1", now.AddMinutes(5));
        Assert.Equal([Url(7), Url(7)], disabled);

        // Once the publish is too old to be still running, the watching ends.
        _source.AutoMergeOn = false;
        await guard.RunAsync("run1", now.AddMinutes(31));
        Assert.False(store.Get(_task.Id)!.On);
    }

    [Fact]
    public async Task A_publish_that_stores_the_same_decision_again_during_a_switch_off_is_not_stored_off()
    {
        var now = DateTimeOffset.UtcNow;
        var judged = new Autopilot.Core.PullRequests.AutoMergeDecision(true, "on", HeadA);
        var again = true;
        var (guard, store, disabled) = Guard(url =>
        {
            if (url == Url(8) && again)
            {
                again = false;
                PublishAsync(now.AddMinutes(1), () => Task.FromResult(judged)).GetAwaiter().GetResult();
            }

            return null;
        });
        await PublishAsync(now, () => Task.FromResult(judged));
        _source.Listed = [Pull(8, "autopilot/1", HeadA)];

        await guard.RunAsync("run1", now.AddMinutes(1));

        Assert.True(store.Get(_task.Id)!.On);
        _source.Listed = [Pull(7, "autopilot/1", HeadB)];
        await guard.RunAsync("run1", now.AddMinutes(2));
        Assert.Equal([Url(8), Url(7)], disabled);
    }

    [Fact]
    public async Task A_switch_off_that_works_while_a_publish_runs_ends_the_failure_and_keeps_watching()
    {
        var (guard, store, _) = Guard(_ => null);
        var now = DateTimeOffset.UtcNow;
        store.Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "still ON", HeadA, SwitchOffFailed: true, FailedPullRequests: "7"));
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;

        await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(now, async () =>
        {
            await guard.RunAsync("run1", now.AddMinutes(1));
            throw new InvalidOperationException("the pool was stopped");
        }));

        var kept = store.Get(_task.Id)!;
        Assert.True(kept.On);
        Assert.False(kept.SwitchOffFailed);
        Assert.Null(kept.FailedPullRequests);
    }

    [Theory]
    [InlineData("MERGED", "is now merged")]
    [InlineData("CLOSED", "is now closed")]
    public async Task A_closed_task_whose_failed_pull_request_left_the_listing_is_ended_while_another_one_is_listed(string state, string said)
    {
        var (guard, store, _) = await FailedSwitchOffOfSevenAsync();
        _tasks.Close(_task.Number);
        _source.Listed = [Ended(8, state)];

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.False(store.Get(_task.Id)!.On);
        Assert.Contains(Url(8) + " " + said, Assert.Single(Reports()).Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_decision_is_bound_to_its_pull_request_and_an_older_one_for_the_same_commit_decides_nothing_about_a_new_one()
    {
        var (guard, store, disabled) = Guard(_ => null);
        await PublishAsync(DateTimeOffset.UtcNow, () => Task.FromResult(new Autopilot.Core.PullRequests.AutoMergeDecision(true, "on", HeadA)));
        Assert.Equal("7", store.Get(_task.Id)!.PullRequest);

        _source.Listed = [Pull(7, "autopilot/1", HeadA), Pull(8, "autopilot/1", HeadA)];
        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.Equal([Url(8)], disabled);
        Assert.Contains("pull request #7", Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue)).Summary, StringComparison.Ordinal);
    }

    private sealed class Publishes(Func<Task<Autopilot.Core.PullRequests.AutoMergeDecision>> publish) : IPublisher
    {
        public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct) =>
            new(true, Url(7), null, AutoMerge: await publish());
    }

    private Task<PublishResult> PublishAsync(DateTimeOffset at, Func<Task<Autopilot.Core.PullRequests.AutoMergeDecision>> publish) =>
        new AutoMergeRecordingPublisher(new Publishes(publish), _tasks, TestClock.At(at)).PublishAsync(
            new PublishRequest(new WorkItem(_task.Id, "Add the thing", string.Empty, []), "autopilot/1", string.Empty, new GateDecision(GateOutcome.Passed, []), null!), default);

    [Fact]
    public async Task A_publish_of_the_same_commit_during_a_look_is_not_stored_off()
    {
        var (guard, store, _) = Guard(_ => null);
        var same = store.Get(_task.Id)!;
        _source.WhileListing = () => PublishAsync(DateTimeOffset.UtcNow, () => Task.FromResult(same)).GetAwaiter().GetResult();

        await guard.RunAsync("run1", DateTimeOffset.UtcNow);

        Assert.True(store.Get(_task.Id)!.On);
    }

    [Fact]
    public async Task A_look_while_a_publish_runs_keeps_the_decision_on_also_when_the_publish_dies_before_it_stores()
    {
        var (guard, store, disabled) = Guard(_ => null);
        var now = DateTimeOffset.UtcNow;

        // Auto-merge is off between the publisher's switch-off and its switch-on; it is on again when the publish dies.
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(now, async () =>
        {
            await guard.RunAsync("run1", now.AddMinutes(1));
            throw new InvalidOperationException("the pool was stopped");
        }));
        Assert.True(store.Get(_task.Id)!.On);

        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;
        await guard.RunAsync("run1", now.AddMinutes(10));

        Assert.Equal([Url(7)], disabled);
    }

    [Fact]
    public async Task A_switch_on_without_an_answer_is_watched_for_half_an_hour_and_the_history_does_not_say_on()
    {
        var (guard, store, disabled) = Guard(_ => null);
        var now = DateTimeOffset.UtcNow;
        await PublishAsync(now, () => Task.FromResult(new Autopilot.Core.PullRequests.AutoMergeDecision(true, "no answer", HeadA, Unconfirmed: true)));
        var history = _tasks.Show(_task.Number)!.History.Select(h => h.Summary).ToList();
        Assert.Contains("Auto-merge may be on.", history);
        Assert.DoesNotContain("Auto-merge on.", history);

        await guard.RunAsync("run1", now.AddMinutes(29));
        Assert.True(store.Get(_task.Id)!.On);
        await guard.RunAsync("run1", now.AddMinutes(31));
        Assert.False(store.Get(_task.Id)!.On);
        Assert.Empty(disabled);
    }

    [Fact]
    public async Task The_look_runs_before_the_other_work_even_when_that_work_fails_and_again_after_it()
    {
        var (guard, _, disabled) = Guard(_ => "permission denied");
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadB;
        var before = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.RunAroundAsync("run1", () => DateTimeOffset.UtcNow, _ =>
        {
            before = disabled.Count;
            throw new InvalidOperationException("the requeue failed");
        }, default));

        Assert.Equal(1, before);
        Assert.Equal(2, disabled.Count);
    }

    [Fact]
    public async Task A_head_moved_by_the_other_work_is_caught_right_after_it()
    {
        var (guard, _, disabled) = Guard(_ => null);
        _source.AutoMergeOn = true;
        _source.HeadSha = HeadA;

        await guard.RunAroundAsync("run1", () => DateTimeOffset.UtcNow, _ => { _source.HeadSha = HeadB; return Task.CompletedTask; }, default);

        Assert.Equal([Url(7)], disabled);
    }
}
