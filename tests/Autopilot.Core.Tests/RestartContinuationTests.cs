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
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A restart of the pool goes on with the work of the stopped run: its edits, its finished steps, its agent session.</summary>
public sealed class RestartContinuationTests : IDisposable
{
    private const string Branch = "autopilot/001";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly List<AgentRunRequest> _requests = [];

    /// <summary>The session the checkpoint held each time the pipeline asked the runner to sweep.</summary>
    private readonly List<string?> _sweptWith = [];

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
                Thread.Sleep(200 * attempt); // pause-allowed: retry while Windows lets go of a temporary folder
            }
        }
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    private sealed class CountingFacts(string? firstTestFailure = null) : IGateFactsCollector
    {
        public int Runs { get; private set; }

        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            Runs++;
            return Runs == 1 && firstTestFailure is not null
                ? Task.FromResult(new GateInput([], new TestFacts(true, false, 1, 2, 0, firstTestFailure), evidence))
                : new PassingFacts().CollectAsync(workItemId, baseCommit, headCommit, evidence, ct);
        }
    }

    private sealed class Agent(Func<AgentRunRequest, AgentRunResult> respond, AgentCapabilities capabilities, Action? sweep = null) : IAgentRunner
    {
        public AgentCapabilities Capabilities => capabilities;

        public void SweepSessions() => sweep?.Invoke();

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static AgentRunResult Answer(object structured) =>
        new(true, "done", JsonSerializer.SerializeToElement(structured), 3, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    private static AgentRunResult Implemented() => Answer(new { summary = "s", testsThatProveIt = new[] { "t" }, doubts = Array.Empty<string>() });

    private static AgentRunResult Approved() => Answer(new { verdict = "approve", findings = Array.Empty<string>() });

    private static AgentRunResult Failed(string error, int turns = 4, AgentFailureKind? kind = null) =>
        new(false, string.Empty, null, turns, TokenUsage.Zero, TimeSpan.FromSeconds(1), null, error, Kind: kind);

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

    private async Task InitAsync(string task = "# A\nDo A.\n")
    {
        _git = new GitClient(Root);

        // Copied from a template built once per test host; this test writes only to its copy.
        var template = await Autopilot.TestSupport.RepoTemplates.GetAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            [".autopilot/tasks/001-a.md"] = task,
        });
        Autopilot.TestSupport.RepoTemplates.CopyFolder(template, Root);
    }

    private static AutopilotConfig Config(bool resumeSession = true) => new()
    {
        WritablePaths = ["src/**"],
        Pool = new PoolConfig { Retry = new PoolRetryConfig { ResumeSession = resumeSession } },
    };

    /// <summary>A pipeline over the test repository; <paramref name="implement"/> and <paramref name="review"/> play the agents.</summary>
    private async Task<AutopilotPipeline> PipelineAsync(
        Func<AgentRunRequest, AgentRunResult> implement, Func<AgentRunRequest, AgentRunResult>? review = null,
        AutopilotConfig? config = null, object[]? slices = null, Func<GateInput, AutopilotConfig, GateDecision>? gate = null,
        bool reviewEachSlice = false, Func<string, SliceCommandResult>? check = null, TextWriter? log = null,
        AgentCapabilities capabilities = AgentCapabilities.Resume, IGateFactsCollector? facts = null, Autopilot.Core.Workspace.ClaudeSignInRotation? signIns = null,
        Func<AutopilotPipelineOptions, AutopilotPipelineOptions>? adjust = null)
    {
        var options = new AutopilotPipelineOptions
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
                        : (object)new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low", slices, reviewEachSlice });
                }

                _requests.Add(request);
                return request.Role == AgentRole.Implementer ? implement(request) : (review?.Invoke(request) ?? Approved());
            }, capabilities, () => _sweptWith.Add(RunCheckpoint.LoadAsync(RunFolder).GetAwaiter().GetResult()?.Session?.Id)),
            Publisher = new LocalPublisher(Root),
            Git = _git,
            Facts = facts ?? new PassingFacts(),
            WorktreeRoot = Worktrees,
            EvaluateGate = gate ?? ((_, _) => new GateDecision(GateOutcome.Passed, [])),
            RunSliceCommand = (command, _, _) => Task.FromResult(check?.Invoke(command) ?? new SliceCommandResult(true, "ok")),
            Log = log ?? TextWriter.Null,
            SignIns = signIns,
        };
        var pipeline = new AutopilotPipeline(adjust?.Invoke(options) ?? options);
        if (_requests.Count == 0)
        {
            await pipeline.TriageAsync("001", CancellationToken.None);
        }

        return pipeline;
    }

    /// <summary>What the pool does before it runs a task whose earlier run stopped.</summary>
    private Task<string?> ReleaseAsync() => new RunLeftovers(_git, "autopilot/", () => ["main"]).ReleaseAsync("001", CancellationToken.None);

    private IReadOnlyList<AgentRole> Roles() => [.. _requests.Select(r => r.Role)];

    private async Task InterruptDuringImplementerAsync(Autopilot.Core.Workspace.ClaudeSignInRotation? signIns = null)
    {
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            throw new OperationCanceledException();
        }, signIns: signIns);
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
    public async Task A_run_that_dropped_its_session_asks_the_runner_to_sweep_it()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Implemented();
        });

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Null(Assert.Single(_sweptWith));
    }

    [Fact]
    public async Task An_interrupted_run_sweeps_while_the_checkpoint_still_holds_the_session()
    {
        await InitAsync();

        await InterruptDuringImplementerAsync();

        Assert.Equal(Assert.Single(_requests).SessionId, Assert.Single(_sweptWith));
    }

    [Fact]
    public void The_project_skill_wrapper_forwards_the_sweep()
    {
        var swept = 0;
        IAgentRunner wrapped = new Autopilot.Core.Roles.ProjectSkillRunner(new Agent(_ => Implemented(), AgentCapabilities.None, () => swept++), Root);

        wrapped.SweepSessions();

        Assert.Equal(1, swept);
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
    public async Task A_resumed_session_keeps_the_sign_in_that_started_it()
    {
        await InitAsync();
        var workspace = new Ws(Path.Combine(_dir, "ws"));
        var signIns = new Autopilot.Core.Workspace.ClaudeSignIns(new Autopilot.Core.Workspace.WorkspaceSettings(workspace));
        signIns.Add("one", Path.Combine(_dir, "one"));
        signIns.Add("two", Path.Combine(_dir, "two"));
        var rotation = new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace);

        await InterruptDuringImplementerAsync(rotation);
        var first = Assert.Single(_requests);
        Assert.Equal("one", first.SignIn);
        await ReleaseAsync();

        // The turn has moved on to "two", but the interrupted session lives in the folder of "one".
        var next = await PipelineAsync(_ => Implemented(), signIns: rotation);
        await next.ImplementAsync("001", CancellationToken.None);

        var resumed = _requests.Single(r => r.ResumeSession);
        Assert.Equal("one", resumed.SignIn);
        Assert.Equal(first.SessionId, resumed.SessionId);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task A_resumed_session_on_a_sign_in_whose_plan_ended_starts_new_on_the_other_one_or_is_kept_without_one(int turns, bool otherIsOut)
    {
        await InitAsync();
        var workspace = new Ws(Path.Combine(_dir, "ws"));
        var signIns = new Autopilot.Core.Workspace.ClaudeSignIns(new Autopilot.Core.Workspace.WorkspaceSettings(workspace));
        signIns.Add("one", Path.Combine(_dir, "one"));
        signIns.Add("two", Path.Combine(_dir, "two"));
        var rotation = new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace);
        await InterruptDuringImplementerAsync(rotation);
        var first = Assert.Single(_requests);
        await ReleaseAsync();

        var next = await PipelineAsync(r =>
        {
            if (!r.ResumeSession)
            {
                return Implemented();
            }

            rotation.MarkPlanEnded("one");
            if (otherIsOut)
            {
                rotation.MarkLost("two", "lost");
            }

            return Failed(Autopilot.Core.Evals.PlanEnded.ErrorText("said so"), turns: turns) with { Kind = AgentFailureKind.PlanEnded };
        }, signIns: rotation);
        var result = await next.ImplementAsync("001", CancellationToken.None);

        var runs = _requests.Where(r => r.Role == AgentRole.Implementer).Skip(1).ToList();
        if (otherIsOut)
        {
            Assert.Equal([(true, "one")], runs.Select(r => (r.ResumeSession, r.SignIn!)));
            Assert.Equal(first.SessionId, (await RunCheckpoint.LoadAsync(RunFolder))!.Session!.Id);
            return;
        }

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal([(true, "one"), (false, "two")], runs.Select(r => (r.ResumeSession, r.SignIn!)));
        Assert.NotEqual(first.SessionId, runs[1].SessionId);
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

    private sealed class CutOffOnceFacts(int cutOffs = 1) : IGateFactsCollector
    {
        public int Runs { get; private set; }

        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            ++Runs <= cutOffs ? throw new OperationCanceledException() : new PassingFacts().CollectAsync(workItemId, baseCommit, headCommit, evidence, ct);
    }

    // Task 1199: the pool died inside the gate's test step; the next run gates the same head and runs no implementer or reviewer.
    [Fact]
    public async Task A_gate_cut_off_by_a_dead_pool_runs_again_on_the_same_head_without_the_implementer_and_the_reviewer()
    {
        await InitAsync();
        var facts = new CutOffOnceFacts();
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Implemented();
        }, facts: facts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        var head = await GitAsync("rev-parse", Branch);
        Assert.Equal([AgentRole.Implementer, AgentRole.Reviewer], Roles());
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var tasks = new PipelinePoolTasks(pipeline, new LocalWorkItemSource(Root), new TriageStore(Root), null, _git, config, integration);
        Assert.True(await tasks.ApprovedAssertionHoldAsync("001", CancellationToken.None));
        _requests.Clear();

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Empty(_requests);
        Assert.Equal(2, facts.Runs);
        Assert.Equal(head, await GitAsync("rev-parse", Branch));
    }

    // A comment a person wrote after the cut-off gate is unread: the gate is not resumed alone, the change is reworked.
    [Fact]
    public async Task A_comment_after_a_cut_off_gate_makes_the_next_run_a_rework()
    {
        await InitAsync();
        IReadOnlyList<string> notes = [];
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Implemented();
        }, facts: new CutOffOnceFacts(), adjust: o => o with { PersonNotes = _ => notes });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var tasks = new PipelinePoolTasks(pipeline, new LocalWorkItemSource(Root), new TriageStore(Root), null, _git, config, integration);
        Assert.True(await tasks.ApprovedAssertionHoldAsync("001", CancellationToken.None));
        _requests.Clear();
        notes = ["Rename the helper."];

        Assert.False(await tasks.ApprovedAssertionHoldAsync("001", CancellationToken.None));
        // The pool keeps the branch of the stopped run as the first attempt before the retry.
        await _git.KeepBranchAsync(Branch, $"{Branch}-attempt-1", CancellationToken.None);
        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Contains(AgentRole.Implementer, Roles());
        Assert.Contains(AgentRole.Reviewer, Roles());
    }

    // The comment that approves held assertion changes is a decision, not a send-back: a gate cut off after it resumes on the same head.
    [Fact]
    public async Task An_approval_comment_does_not_stop_a_cut_off_gate_from_resuming_alone()
    {
        await InitAsync();
        var approval = new Autopilot.Core.Tasks.TaskComment(1, 1, "ihor", Autopilot.Core.Tasks.PersonNotes.ApprovalPrefix + " (head abc):\n\n- t.cs: `1` -> `2`", DateTimeOffset.UtcNow, false);
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Implemented();
        }, facts: new CutOffOnceFacts(), adjust: o => o with { PersonNotes = _ => Autopilot.Core.Tasks.PersonNotes.After([approval], null, "ihor") });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        var head = await GitAsync("rev-parse", Branch);
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var tasks = new PipelinePoolTasks(pipeline, new LocalWorkItemSource(Root), new TriageStore(Root), null, _git, config, integration);
        Assert.True(await tasks.ApprovedAssertionHoldAsync("001", CancellationToken.None));
        _requests.Clear();

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Empty(_requests);
        Assert.Equal(head, await GitAsync("rev-parse", Branch));
    }

    // A gate that keeps killing the pool is resumed alone once; a second cut-off on the same head goes the normal way (budget).
    [Fact]
    public async Task A_gate_cut_off_twice_on_the_same_head_is_not_resumed_alone_a_second_time()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(r =>
        {
            Edit(r.WorkingDirectory);
            return Implemented();
        }, facts: new CutOffOnceFacts(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var tasks = new PipelinePoolTasks(pipeline, new LocalWorkItemSource(Root), new TriageStore(Root), null, _git, config, integration);
        Assert.True(await tasks.ApprovedAssertionHoldAsync("001", CancellationToken.None));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));

        Assert.False(await tasks.ApprovedAssertionHoldAsync("001", CancellationToken.None));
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
    public async Task A_runner_that_cannot_resume_gets_no_session_even_with_resume_switched_on()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(
            r =>
            {
                Edit(r.WorkingDirectory);
                return Implemented();
            },
            capabilities: AgentCapabilities.None);

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.All(_requests, r => Assert.Null(r.SessionId));
        Assert.All(_requests, r => Assert.False(r.ResumeSession));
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

    // ADR 0060: a kept attempt was made for another text.
    private async Task<(AutopilotPipeline Pipeline, StringWriter Log)> RejectedAttemptThenAsync(bool editText)
    {
        await InitAsync();
        var log = new StringWriter();
        var runs = 0;
        var pipeline = await PipelineAsync(
            r =>
            {
                // A later run of the same agent changes another file: with the same change, the same parent and the
                // same second, git would make the very same commit, and the attempt branch could not be told apart
                // from the new branch.
                Edit(r.WorkingDirectory, runs++ == 0 ? "old.txt" : "later.txt", "old work");
                return Implemented();
            },
            gate: (_, _) => new GateDecision(GateOutcome.Rejected, [new GateFinding("tests.failed", "A test fails.")]),
            log: log);
        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        await ReleaseAsync();
        Assert.True(await _git.BranchExistsAsync($"{Branch}-attempt-1"));
        if (editText)
        {
            File.AppendAllText(Path.Combine(Root, ".autopilot", "tasks", "001-a.md"), "Only the docs.\n");
            await pipeline.TriageAsync("001", CancellationToken.None);
        }

        _requests.Clear();
        return (pipeline, log);
    }

    [Fact]
    public async Task A_changed_task_text_starts_the_next_attempt_clean_from_the_base()
    {
        var (pipeline, log) = await RejectedAttemptThenAsync(editText: true);

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Contains("001: the task text changed since attempt 1; starting clean from main;", log.ToString(), StringComparison.Ordinal);
        Assert.False(await _git.IsAncestorAsync($"{Branch}-attempt-1", Branch));
        Assert.Equal("old work", await GitAsync("show", $"{Branch}-attempt-1:src/old.txt"));
    }

    [Fact]
    public async Task The_same_task_text_continues_the_kept_attempt()
    {
        var (pipeline, log) = await RejectedAttemptThenAsync(editText: false);

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Contains("001: continued from attempt 1", log.ToString(), StringComparison.Ordinal);
        Assert.True(await _git.IsAncestorAsync($"{Branch}-attempt-1", Branch));
    }

    [Fact]
    public async Task An_attempt_from_before_the_text_was_recorded_still_continues()
    {
        var (pipeline, log) = await RejectedAttemptThenAsync(editText: true);
        File.Delete(Path.Combine(RunFolder, AutopilotPipeline.AttemptTextFileName));

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Contains("001: continued from attempt 1", log.ToString(), StringComparison.Ordinal);
        Assert.True(await _git.IsAncestorAsync($"{Branch}-attempt-1", Branch));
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

    private static readonly object[] TwoSlices =
        [new { title = "Add the first number end to end", description = "one" }, new { title = "Add the second number end to end", description = "two" }];

    private const string Finding = "Check the first number for null";

    private const string Limit = "You've hit your limit · resets 7pm";

    private static AgentRunResult ChangesRequested() => Answer(new { verdict = "request-changes", findings = new[] { new { severity = "major", file = "src/A.cs", line = 1, text = Finding, scenario = "A null first number throws.", fix = "Guard against null." } } });

    private static bool IsConflictRun(AgentRunRequest request) => request.Prompt.Contains("## Files with conflicts", StringComparison.Ordinal);

    private static bool IsSliceFix(AgentRunRequest request) => request.Prompt.Contains("## Reviewer findings", StringComparison.Ordinal);

    private static bool IsSliceRound(AgentRunRequest request) => request.Prompt.Contains("This work item runs as a plan", StringComparison.Ordinal);

    private static AutopilotConfig BuildConfig() => Config() with { Commands = new CommandsConfig { Build = "build" } };

    private static Func<AgentRunRequest, AgentRunResult> Writes(string name) => r =>
    {
        Edit(r.WorkingDirectory, name);
        return Implemented();
    };

    // A run that committed both slices and was stopped during the final review; then the base got its own src/1.txt.
    private async Task FinishedSlicesThenAConflictingBaseAsync()
    {
        var count = 0;
        var pipeline = await PipelineAsync(
            r =>
            {
                Edit(r.WorkingDirectory, $"{++count}.txt");
                return Implemented();
            },
            _ => throw new OperationCanceledException(),
            slices: TwoSlices);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        await ReleaseAsync();
        Edit(Root, "1.txt", "base");
        await _git.CommitAllAsync(Root, "the base moved on");
    }

    private static AgentRunResult Resolve(AgentRunRequest request)
    {
        if (IsConflictRun(request))
        {
            Edit(request.WorkingDirectory, "1.txt", "base and work");
        }

        return Implemented();
    }

    [Fact]
    public async Task A_conflict_with_the_base_is_resolved_and_the_finished_slices_are_not_implemented_again()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var before = _requests.Count;
        var next = await PipelineAsync(Resolve, slices: TwoSlices);

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.True(IsConflictRun(_requests[before]));
        Assert.DoesNotContain(_requests.Skip(before), IsSliceRound);
        Assert.Equal("base and work", await GitAsync("show", $"{Branch}:src/1.txt"));
        Assert.Equal("work", await GitAsync("show", $"{Branch}:src/2.txt"));
        Assert.True(await _git.IsAncestorAsync($"{Branch}-attempt-1", Branch));
    }

    [Fact]
    public async Task A_conflict_the_agent_does_not_resolve_starts_clean_and_keeps_the_attempt_branch()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var log = new StringWriter();
        var count = 0;
        var next = await PipelineAsync(
            r =>
            {
                if (!IsConflictRun(r))
                {
                    Edit(r.WorkingDirectory, $"new-{++count}.txt");
                }

                return Implemented();
            },
            slices: TwoSlices, log: log);

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Contains("Starting clean", log.ToString(), StringComparison.Ordinal);
        Assert.Equal("work", await GitAsync("show", $"{Branch}-attempt-1:src/2.txt"));
    }

    [Fact]
    public async Task A_usage_limit_kind_while_resolving_stops_the_run_although_the_text_says_nothing()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var log = new StringWriter();
        var limited = await PipelineAsync(_ => Failed("it stopped", turns: 0, kind: AgentFailureKind.UsageLimit), slices: TwoSlices, log: log);

        var stopped = await limited.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, stopped.Outcome);
        Assert.DoesNotContain("Starting clean", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_timeout_kind_while_resolving_is_not_an_infrastructure_error_even_with_limit_text()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var log = new StringWriter();
        var timedOut = await PipelineAsync(_ => Failed(Limit, turns: 0, kind: AgentFailureKind.Timeout), slices: TwoSlices, log: log);

        await timedOut.ImplementAsync("001", CancellationToken.None);

        Assert.Contains("Starting clean", log.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AgentFailureKind.UsageLimit, "x", true)]
    [InlineData(AgentFailureKind.Auth, "x", true)]
    [InlineData(AgentFailureKind.Policy, "x", true)]
    [InlineData(AgentFailureKind.Timeout, "You've hit your limit", false)]
    [InlineData(AgentFailureKind.Protocol, "You've hit your limit", false)]
    [InlineData(AgentFailureKind.Other, "You've hit your limit", true)]
    [InlineData(AgentFailureKind.Other, "boom", false)]
    [InlineData(null, "You've hit your limit", true)]
    [InlineData(null, "boom", false)]
    public void ClassifyRun_uses_the_kind_and_falls_back_to_the_text(AgentFailureKind? kind, string error, bool infrastructure)
    {
        Assert.Equal(infrastructure, Autopilot.Core.Evals.InfrastructureErrors.ClassifyRun(Failed(error, kind: kind)) is not null);
    }

    [Fact]
    public async Task A_usage_limit_while_resolving_stops_the_run_and_the_next_one_still_has_the_work()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var log = new StringWriter();
        var limited = await PipelineAsync(_ => Failed(Limit, turns: 0), slices: TwoSlices, log: log);

        var stopped = await limited.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, stopped.Outcome);
        Assert.Contains("hit your limit", stopped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Starting clean", log.ToString(), StringComparison.Ordinal);
        await ReleaseAsync();
        var before = _requests.Count;
        var next = await PipelineAsync(Resolve, slices: TwoSlices);

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.DoesNotContain(_requests.Skip(before), IsSliceRound);
        Assert.Equal("work", await GitAsync("show", $"{Branch}:src/2.txt"));
    }

    [Fact]
    public async Task A_failed_check_after_a_resolved_conflict_keeps_the_work_and_goes_to_the_implementer()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var before = _requests.Count;
        var checks = 0;
        var next = await PipelineAsync(Resolve, slices: TwoSlices, config: BuildConfig(),
            check: _ => ++checks == 1 ? new SliceCommandResult(false, "error CS0246") : new SliceCommandResult(true, "ok"));

        await next.ImplementAsync("001", CancellationToken.None);

        var after = _requests.Skip(before).Where(r => r.Role == AgentRole.Implementer).ToList();
        Assert.Equal(2, after.Count);
        Assert.Contains("the build command failed", after[1].Prompt, StringComparison.Ordinal);
        Assert.Equal("work", await GitAsync("show", $"{Branch}:src/2.txt"));
    }

    private static AutopilotConfig BuildAndTestConfig() => Config() with { Commands = new CommandsConfig { Build = "build", Test = "test" } };

    [Fact]
    public async Task After_a_resolved_conflict_the_tests_run_only_in_the_gate()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var commands = new List<string>();
        var facts = new CountingFacts();
        var next = await PipelineAsync(Resolve, slices: TwoSlices, config: BuildAndTestConfig(), facts: facts, check: command =>
        {
            commands.Add(command);
            return new SliceCommandResult(true, "ok");
        });

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["build"], commands);
        Assert.Equal(1, facts.Runs);
    }

    [Fact]
    public async Task A_test_failure_the_gate_finds_after_a_resolved_conflict_goes_to_the_implementer()
    {
        await InitAsync();
        await FinishedSlicesThenAConflictingBaseAsync();
        var before = _requests.Count;
        var gates = 0;
        var next = await PipelineAsync(
            r =>
            {
                if (IsConflictRun(r))
                {
                    return Resolve(r);
                }

                Edit(r.WorkingDirectory, "fix.txt");
                return Implemented();
            },
            slices: TwoSlices, config: BuildAndTestConfig(), facts: new CountingFacts("Failed MergedTreeTest"),
            gate: (_, _) => ++gates == 1
                ? new GateDecision(GateOutcome.Rejected, [new GateFinding("tests.pass", "The tests failed.")])
                : new GateDecision(GateOutcome.Passed, []));

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var after = _requests.Skip(before).Where(r => r.Role == AgentRole.Implementer).ToList();
        Assert.Equal(2, after.Count);
        Assert.Contains("Failed MergedTreeTest", after[1].Prompt, StringComparison.Ordinal);
        Assert.Equal("work", await GitAsync("show", $"{Branch}:src/fix.txt"));
    }

    private static readonly GateFinding NeedsPersonFinding = new("paths.needs-person", "Changed files that always need a person to review: src/Autopilot.Core/Prompts/reviewer.md.", HighRisk: true);

    [Fact]
    public async Task A_change_whose_only_finding_is_needs_person_is_published_as_a_draft_without_a_retry()
    {
        await InitAsync();
        var gates = 0;
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); return Implemented(); },
            gate: (_, _) => { gates++; return new GateDecision(GateOutcome.Rejected, [NeedsPersonFinding]); });

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(1, gates);
        Assert.Single(_requests, r => r.Role == AgentRole.Implementer);
        Assert.Empty(result.Decision?.Findings ?? []);
        Assert.Contains(result.Decision!.Warnings, w => w.RuleId == "paths.needs-person" && w.Message.Contains("not auto-merged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_needs_person_change_with_a_failing_test_gets_a_fix_round_about_the_test_only_and_then_waits_for_a_person()
    {
        await InitAsync();
        var gates = 0;
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory, $"{Guid.NewGuid():N}.txt"); return Implemented(); },
            gate: (_, _) => ++gates == 1
                ? new GateDecision(GateOutcome.Rejected, [NeedsPersonFinding, new GateFinding("tests.pass", "The tests failed: MyTest.")])
                : new GateDecision(GateOutcome.Rejected, [NeedsPersonFinding]));

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var implementer = _requests.Where(r => r.Role == AgentRole.Implementer).ToList();
        Assert.Equal(2, implementer.Count);
        Assert.DoesNotContain("needs-person", implementer[1].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("always need a person", implementer[1].Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_needs_person_change_with_another_finding_that_cannot_be_fixed_is_still_rejected_without_the_needs_person_finding()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); return Implemented(); },
            gate: (_, _) => new GateDecision(GateOutcome.Rejected, [NeedsPersonFinding, new GateFinding("scope.files", "Too many files.")]));

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["scope.files"], result.Decision!.Findings.Select(f => f.RuleId));
        Assert.DoesNotContain("needs-person", result.Message, StringComparison.Ordinal);
    }

    private const string SecurityHold = "security.answered-hold";

    private const string WordsTask = "# Token check\nChange the sign-in check.\n";

    private const string LabelTask = "# A\nLabels: Security\nDo A.\n";

    private static readonly TaskQuestion[] AnsweredQuestion =
        [new("Which scope?", DateTimeOffset.UnixEpoch, "Only the login page.", DateTimeOffset.UnixEpoch.AddHours(1))];

    // Set when the implementer ran, so a test can change what the gate step reads after the task was let in.
    private bool _built;

    private async Task<ImplementResult> RunGateStepAsync(string task, Func<AutopilotPipelineOptions, AutopilotPipelineOptions> adjust)
    {
        await InitAsync(task);
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); _built = true; return Implemented(); }, adjust: adjust);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        return result;
    }

    private async Task AssertHeldAsync(ImplementResult result)
    {
        Assert.Contains(result.Decision!.Warnings, w => w.RuleId == SecurityHold);
        Assert.Equal(SecurityHold, result.NeedsPersonHold?.RuleId);
        Assert.Contains("gate hold:", await File.ReadAllTextAsync(Path.Combine(RunFolder, "gate-log.txt")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(WordsTask)]
    [InlineData(LabelTask)]
    public async Task The_gate_step_holds_an_answered_security_task_by_its_words_or_its_label(string task) =>
        await AssertHeldAsync(await RunGateStepAsync(task, o => o with { EarlierQuestions = _ => AnsweredQuestion }));

    [Fact]
    public async Task The_gate_step_holds_a_security_task_with_any_local_comment() =>
        await AssertHeldAsync(await RunGateStepAsync(LabelTask, o => o with
        {
            EarlierQuestions = _ => _built ? [] : AnsweredQuestion,
            LocalAnswers = _ => ["Raise the priority of this one."],
        }));

    [Fact]
    public async Task The_gate_step_holds_a_security_task_whose_text_carries_an_answer_from_a_person() =>
        await AssertHeldAsync(await RunGateStepAsync(LabelTask + "\n## Answer from a person\n\nOnly the login page.\n",
            o => o with { EarlierQuestions = _ => AnsweredQuestion }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_gate_step_holds_a_security_task_when_the_answers_cannot_be_read(bool questionsFail)
    {
        var result = await RunGateStepAsync(LabelTask, o => questionsFail
            ? o with { EarlierQuestions = _ => _built ? throw new IOException("locked") : AnsweredQuestion }
            : o with
            {
                EarlierQuestions = _ => _built ? [] : AnsweredQuestion,
                LocalAnswers = _ => _built ? throw new IOException("locked") : [],
            });

        await AssertHeldAsync(result);
        Assert.Contains("could not be read", result.NeedsPersonHold!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LabelTask)]
    [InlineData(LabelTask + "\n## Answer from a person\n\nOnly the login page.\n")]
    public async Task A_labelled_task_nobody_answered_in_its_history_gets_no_implementer(string task)
    {
        await InitAsync(task);
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); return Implemented(); },
            adjust: o => o with { EarlierQuestions = _ => [], LocalAnswers = _ => [], PersonCommented = _ => false });

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.NotReady, result.Outcome);
        Assert.Contains("no answer of a person was found", result.Message, StringComparison.Ordinal);
        Assert.Empty(_requests);
    }

    [Theory]
    [InlineData("# A\nDo A.\n")]
    public async Task The_gate_step_does_not_hold_a_task_that_is_not_about_security(string task)
    {
        var result = await RunGateStepAsync(task,
            o => o with { EarlierQuestions = _ => throw new IOException("locked"), LocalAnswers = _ => throw new IOException("locked") });

        Assert.DoesNotContain(result.Decision!.Warnings, w => w.RuleId == SecurityHold);
        Assert.Null(result.NeedsPersonHold);
    }

    [Fact]
    public async Task The_gate_step_holds_a_security_task_when_the_answers_are_not_wired()
    {
        var result = await RunGateStepAsync(LabelTask, o => o with { EarlierQuestions = _ => _built ? [] : AnsweredQuestion });

        await AssertHeldAsync(result);
        Assert.Contains("could not be read", result.NeedsPersonHold!.Message, StringComparison.Ordinal);
    }

    private const string ForbiddingTask = "# Import daily prices\nImport them.\n\nDo not change anything about tokens or access.\n";

    private sealed class ChangedFacts(string path) : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([new FileChange(path, FileChangeKind.Modified, 1, 0)], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    // ADR 0345: the gate step gives the hold the question, the answer, the changed files and the risk paths of the project.
    [Theory]
    [InlineData("Which scope?", "Only closing prices.", "src/a.txt", null)]
    [InlineData("May the login page change?", "No.", "src/a.txt", "the word `login` in the question of triage")]
    [InlineData("Which scope?", "Rotate the password too.", "src/a.txt", "the word `password` in the answer")]
    [InlineData("Which scope?", "Only closing prices.", "src/Auth/Session.cs", "a changed file on a risk path: `src/Auth/Session.cs`")]
    public async Task The_gate_step_judges_an_answered_task_by_its_subject_and_not_by_its_body(string question, string answer, string changed, string? sign)
    {
        var result = await RunGateStepAsync(ForbiddingTask, o => o with
        {
            EarlierQuestions = _ => [new(question, DateTimeOffset.UnixEpoch, answer, DateTimeOffset.UnixEpoch.AddHours(1))],
            LocalAnswers = _ => [],
            PersonCommented = _ => true,
            Facts = new ChangedFacts(changed),
        });

        if (sign is null)
        {
            Assert.Null(result.NeedsPersonHold);
            return;
        }

        await AssertHeldAsync(result);
        Assert.Contains(sign, result.NeedsPersonHold!.Message, StringComparison.Ordinal);
    }

    private sealed class ChangedFactsWithTest(string path) : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput(
                [new FileChange(path, FileChangeKind.Modified, 1, 0), new FileChange("tests/PriceTests.cs", FileChangeKind.Modified, 5, 0)],
                new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    // The real gate decides first: it refuses a change on a risk path, so only what it passes can be held.
    [Theory]
    [InlineData("src/Prices/Import.cs", false)]
    [InlineData("src/Author/List.cs", false)]
    [InlineData("src/Login/LoginController.cs", true)]
    [InlineData("src/Accounts/PasswordHasher.cs", true)]
    [InlineData("src/Tokens/JwtValidator.cs", true)]
    [InlineData("src/Identity/SignIn.cs", true)]
    [InlineData("src/Permissions/RolePolicy.cs", true)]
    [InlineData("src/web/auth.ts", true)]
    [InlineData("src/Crypto/Encryption.cs", true)]
    [InlineData("src/Auth/Session.cs", null)]
    public async Task With_the_real_gate_a_change_is_held_by_the_names_of_its_files(string changed, bool? held)
    {
        await InitAsync(ForbiddingTask);
        var config = Config() with { WritablePaths = ["src/**", "tests/**"] };
        Assert.Equal(new AutopilotConfig().RiskPaths, config.RiskPaths);
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); return Implemented(); }, config: config, gate: MergeGate.Evaluate, adjust: o => o with
        {
            EarlierQuestions = _ => [new("Which prices?", DateTimeOffset.UnixEpoch, "Closing prices.", DateTimeOffset.UnixEpoch.AddHours(1))],
            LocalAnswers = _ => [],
            PersonCommented = _ => true,
            Facts = new ChangedFactsWithTest(changed),
        });

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        if (held is null)
        {
            Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
            Assert.Equal(["paths.risk"], result.Decision!.Findings.Select(f => f.RuleId));
            Assert.Null(result.NeedsPersonHold);
            return;
        }

        Assert.True(result.Outcome == ImplementOutcome.Published, result.Message);
        Assert.Equal(held, result.NeedsPersonHold is not null);
        if (held == true)
        {
            Assert.Contains($"named after security: `{changed}`", result.NeedsPersonHold!.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("low", false)]
    [InlineData("medium", false)]
    [InlineData("high", true)]
    [InlineData(null, true)]
    public async Task The_gate_step_holds_a_word_in_the_body_by_the_risk_triage_gave(string? risk, bool held)
    {
        await InitAsync(ForbiddingTask);
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); return Implemented(); }, adjust: o => o with
        {
            EarlierQuestions = _ => [new("Which prices?", DateTimeOffset.UnixEpoch, "Closing prices.", DateTimeOffset.UnixEpoch.AddHours(1))],
            LocalAnswers = _ => [],
            PersonCommented = _ => true,
            Facts = new ChangedFacts("src/a.txt"),
        });
        var path = ProjectPaths.TriageFolder(Root) + "/001.json";
        var stored = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        stored["result"]!.AsObject().Remove("risk");
        if (risk is not null)
        {
            stored["result"]!["risk"] = risk;
        }

        await File.WriteAllTextAsync(path, stored.ToJsonString());

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(held, result.NeedsPersonHold?.Message.Contains("in the description of a high-risk task", StringComparison.Ordinal) == true);
        Assert.Equal(held, result.NeedsPersonHold is not null);
    }

    [Fact]
    public async Task The_gate_step_searches_the_body_when_triage_rated_the_task_before_a_person_answered()
    {
        await InitAsync(ForbiddingTask);
        var answered = false;
        var pipeline = await PipelineAsync(r => { Edit(r.WorkingDirectory); return Implemented(); }, adjust: o => o with
        {
            EarlierQuestions = _ => answered ? [new("Which prices?", DateTimeOffset.UnixEpoch, "Closing prices.", DateTimeOffset.UnixEpoch.AddHours(1))] : [],
            LocalAnswers = _ => [],
            PersonCommented = _ => true,
            Facts = new ChangedFacts("src/a.txt"),
        });
        answered = true;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        await AssertHeldAsync(result);
        Assert.Contains("rated without the rule of this hold", result.NeedsPersonHold!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_gate_step_searches_the_body_when_the_question_cannot_be_read()
    {
        var result = await RunGateStepAsync(ForbiddingTask, o => o with
        {
            EarlierQuestions = _ => throw new IOException("locked"),
            LocalAnswers = _ => [],
            PersonCommented = _ => true,
            Facts = new ChangedFacts("src/a.txt"),
        });

        await AssertHeldAsync(result);
        Assert.Contains("could not be read", result.NeedsPersonHold!.Message, StringComparison.Ordinal);
    }

    // Runs until the stop in the review of slice 1 or in its fix, releases the leftovers and returns the number of requests.
    private async Task<int> StopDuringSliceReviewAsync(bool duringFix)
    {
        var pipeline = await PipelineAsync(
            r =>
            {
                if (IsSliceFix(r))
                {
                    Edit(r.WorkingDirectory, "half.txt");
                    throw new OperationCanceledException();
                }

                Edit(r.WorkingDirectory, "1.txt");
                return Implemented();
            },
            _ => duringFix ? ChangesRequested() : throw new OperationCanceledException(),
            slices: TwoSlices, reviewEachSlice: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        await ReleaseAsync();
        return _requests.Count;
    }

    private string FirstImplementerPromptAfter(int before) => _requests.Skip(before).First(r => r.Role == AgentRole.Implementer).Prompt;

    [Fact]
    public async Task A_stop_during_the_fix_of_a_slice_keeps_the_review_findings_for_the_next_round()
    {
        await InitAsync();
        var before = await StopDuringSliceReviewAsync(duringFix: true);
        var next = await PipelineAsync(Writes("2.txt"), slices: TwoSlices, reviewEachSlice: true);

        var result = await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var prompt = FirstImplementerPromptAfter(before);
        Assert.Contains("slice 2 of 2", prompt, StringComparison.Ordinal);
        Assert.Contains(Finding, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stop_during_the_review_of_a_slice_reviews_it_again_before_the_next_slice()
    {
        await InitAsync();
        var before = await StopDuringSliceReviewAsync(duringFix: false);
        var next = await PipelineAsync(Writes("2.txt"), slices: TwoSlices, reviewEachSlice: true);

        await next.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(AgentRole.Reviewer, _requests[before].Role);
        Assert.Equal(AgentRole.Implementer, _requests[before + 1].Role);
    }

    [Fact]
    public async Task A_usage_limit_during_the_fix_of_a_slice_stops_the_run_and_keeps_the_findings()
    {
        await InitAsync();
        var pipeline = await PipelineAsync(
            r =>
            {
                if (IsSliceFix(r))
                {
                    return Failed(Limit);
                }

                Edit(r.WorkingDirectory, "1.txt");
                return Implemented();
            },
            _ => ChangesRequested(), slices: TwoSlices, reviewEachSlice: true);

        var stopped = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, stopped.Outcome);
        Assert.Contains("hit your limit", stopped.Message, StringComparison.Ordinal);
        Assert.Equal(2, _requests.Count(r => r.Role == AgentRole.Implementer));
        await ReleaseAsync();
        var before = _requests.Count;
        var next = await PipelineAsync(Writes("2.txt"), slices: TwoSlices, reviewEachSlice: true);

        await next.ImplementAsync("001", CancellationToken.None);

        Assert.Contains(Finding, FirstImplementerPromptAfter(before), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rejected_next_slice_keeps_the_open_review_findings()
    {
        await InitAsync();
        await StopDuringSliceReviewAsync(duringFix: true);
        var rejected = await PipelineAsync(Writes("2.txt"), slices: TwoSlices, reviewEachSlice: true, config: BuildConfig(),
            check: _ => new SliceCommandResult(false, "red"));
        Assert.Equal(ImplementOutcome.Rejected, (await rejected.ImplementAsync("001", CancellationToken.None)).Outcome);
        await ReleaseAsync();
        var before = _requests.Count;
        var next = await PipelineAsync(Writes("3.txt"), slices: TwoSlices, reviewEachSlice: true);

        await next.ImplementAsync("001", CancellationToken.None);

        Assert.Contains(Finding, FirstImplementerPromptAfter(before), StringComparison.Ordinal);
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
        Assert.Null(result?.Decision);
    }

    [Fact]
    public async Task A_task_merged_before_the_stop_carries_a_passed_decision_when_gate_json_shows_an_approved_review()
    {
        await InitAsync();
        await TaskBranchAsync();
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var items = new LocalWorkItemSource(Root);
        var tasks = new PipelinePoolTasks(await PipelineAsync(_ => Implemented()), items, new TriageStore(Root), null, _git, config, integration);
        await new RunCheckpoint(TriageStore.TextHash((await items.GetAsync("001", CancellationToken.None))!))
        {
            GatedHead = await GitAsync("rev-parse", Branch),
        }.SaveAsync(RunFolder);
        await new Autopilot.Core.Local.GateReport(
            Autopilot.Core.Gate.GateOutcome.Passed, false, [], [], 0, 0, 0, true, true, 1, 2, 0, true,
            new Autopilot.Core.Local.GateReportEvidence("001", null, true, "approve", 0, 0)).WriteAsync(RunFolder, CancellationToken.None);
        await GitAsync("update-ref", "refs/heads/integration/x", await GitAsync("rev-parse", Branch));

        var result = await tasks.FinishedEarlierAsync("001", CancellationToken.None);

        Assert.Equal(Autopilot.Core.Gate.GateOutcome.Passed, result?.Decision?.Outcome);
        Assert.Equal(0, PoolRunner.MergesWithoutVerdict(new PoolRunResult([result!], [], [], [], null, null)));
    }

    // ---------- ADR 0051: the integration branch is checked out in a person's folder (the case of task 762) ----------

    private async Task<(PipelinePoolTasks Tasks, IntegrationService Integration, string Gated)> GatedTaskAsync()
    {
        await InitAsync();
        await TaskBranchAsync();
        var (integration, config, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        var items = new LocalWorkItemSource(Root);
        var tasks = new PipelinePoolTasks(await PipelineAsync(_ => Implemented()), items, new TriageStore(Root), null, _git, config, integration);
        var gated = await GitAsync("rev-parse", Branch);
        await new RunCheckpoint(TriageStore.TextHash((await items.GetAsync("001", CancellationToken.None))!)) { GatedHead = gated }.SaveAsync(RunFolder);
        return (tasks, integration, gated);
    }

    private string ManualFolder => Path.Combine(_dir, "integ-merge2");

    [Fact]
    public async Task A_merge_into_a_branch_a_person_checked_out_keeps_the_gated_head_and_merges_once_the_folder_is_free()
    {
        var (tasks, integration, _) = await GatedTaskAsync();
        var published = new ImplementResult("001", ImplementOutcome.Published, "ok", Branch);
        Assert.Null(await tasks.GatedEarlierAsync("001", CancellationToken.None)); // nothing waits before a merge was tried
        await GitAsync("worktree", "add", "--quiet", ManualFolder, "integration/x");

        var busy = await Assert.ThrowsAsync<IntegrationBranchBusyException>(() => tasks.IntegrateAsync(published, CancellationToken.None));

        Assert.Contains("The integration branch integration/x is checked out in ", busy.Message, StringComparison.Ordinal);
        Assert.Contains("integ-merge2", busy.Message, StringComparison.Ordinal);
        Assert.Empty(integration.Info().Merges);
        var waiting = await tasks.GatedEarlierAsync("001", CancellationToken.None);
        Assert.Equal(ImplementOutcome.Published, waiting?.Outcome);
        Assert.Equal(Branch, waiting?.BranchName);

        // The person switches the folder away; only the merge runs.
        await GitAsync("worktree", "remove", "--force", ManualFolder);
        var before = _requests.Count;
        var merged = await tasks.IntegrateAsync(waiting!, CancellationToken.None);

        Assert.True(merged?.Merged, merged?.Message);
        Assert.Equal(before, _requests.Count);
        Assert.Equal("001", Assert.Single(integration.Info().Merges).WorkItemId);
        Assert.Null(await tasks.GatedEarlierAsync("001", CancellationToken.None));
    }

    [Fact]
    public async Task A_gated_head_the_task_branch_no_longer_points_at_is_not_merged_without_a_new_run()
    {
        var (tasks, _, _) = await GatedTaskAsync();
        await GitAsync("worktree", "add", "--quiet", ManualFolder, "integration/x");
        await Assert.ThrowsAsync<IntegrationBranchBusyException>(() =>
            tasks.IntegrateAsync(new ImplementResult("001", ImplementOutcome.Published, "ok", Branch), CancellationToken.None));
        Assert.NotNull(await tasks.GatedEarlierAsync("001", CancellationToken.None));

        // Someone commits on the task branch after the gate: that head was never gated.
        var worktree = Path.Combine(Worktrees, "001");
        await _git.AddWorktreeOnBranchAsync(worktree, Branch);
        Edit(worktree, "later.txt");
        await _git.CommitAllAsync(worktree, "after the gate");
        await _git.RemoveWorktreeAsync(worktree);

        Assert.Null(await tasks.GatedEarlierAsync("001", CancellationToken.None));
    }

    [Fact]
    public async Task The_pool_start_refuses_an_integration_branch_that_is_checked_out_in_another_folder()
    {
        await InitAsync();
        var (integration, _, _) = await IntegrationAsync((_, _) => Task.FromResult((true, string.Empty)));
        Assert.Null(await integration.CheckedOutElsewhereAsync(CancellationToken.None));
        await GitAsync("worktree", "add", "--quiet", ManualFolder, "integration/x");

        var busy = await Assert.ThrowsAsync<IntegrationBranchBusyException>(() => integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal("integration/x", busy.Branch);
        Assert.Contains("integ-merge2", busy.Folder, StringComparison.Ordinal);
        Assert.Equal(IntegrationBranchBusyException.Text("integration/x", busy.Folder), busy.Message);
        Assert.Equal(busy.Message, await integration.CheckedOutElsewhereAsync(CancellationToken.None));

        // A detached checkout of the same commit, which is what the rule for people asks for, does not block the pool.
        await GitAsync("worktree", "remove", "--force", ManualFolder);
        await GitAsync("worktree", "add", "--quiet", "--detach", ManualFolder, "integration/x");
        Assert.Equal("integration/x", await integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None));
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
        public Task<string> CreateBugAsync(string sourceId, string title, string body, CancellationToken ct) => Task.FromResult("#1");
        public Task<IntegrationResult?> IntegrateAsync(ImplementResult result, CancellationToken ct, Action? merging = null, Action? verifying = null) => throw new InvalidOperationException("Already merged.");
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
                await Task.Delay(500, CancellationToken.None); // pause-allowed: slow fake, a pool that does not wait for it is caught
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
