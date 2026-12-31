using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// ADR 0056, the case of task 703: a task branch passed review and the gate, the integration branch moved, and the
/// pool's merge conflicted. The next attempt is a delta attempt on the gated head: the task text and its triage stay,
/// the implementer only resolves the conflict, the reviewer reads only the new part and the gate keeps both approvals.
/// </summary>
public sealed class DeltaAttemptTests : IDisposable
{
    private const string Id = "001";
    private const string Branch = "autopilot/001";
    private const string Integration = "integration/x";
    private const string Shared = "src/shared.txt";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly List<AgentRunRequest> _requests = [];
    private readonly List<string> _gatedHeads = [];
    private int _triages;
    private GitClient _git = null!;
    private Ws _workspace = null!;
    private IntegrationService _integration = null!;
    private AutopilotConfig _config = null!;

    private string Root => Path.Combine(_dir, "repo");

    private string Worktrees => Path.Combine(_dir, "wt");

    private string RunFolder => ProjectPaths.RunFolder(Root, Id);

    private string TaskFile => Path.Combine(Root, ".autopilot", "tasks", "001-a.md");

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

    // The gate's facts: build and tests pass. The first time it is asked, another task lands on the integration branch.
    private sealed class Facts(Func<string, Task> collected) : IGateFactsCollector
    {
        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            await collected(headCommit);
            return new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence);
        }
    }

    private sealed class Agent(Func<AgentRunRequest, AgentRunResult> respond) : IAgentRunner
    {
        public AgentCapabilities Capabilities => AgentCapabilities.None;

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static AgentRunResult Answer(object structured) =>
        new(true, "done", JsonSerializer.SerializeToElement(structured), 3, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    private static AgentRunResult Implemented() => Answer(new { summary = "s", testsThatProveIt = new[] { "t" }, doubts = Array.Empty<string>() });

    private static AgentRunResult Approved() => Answer(new { verdict = "approve", findings = Array.Empty<string>() });

    private static bool IsConflictRun(AgentRunRequest request) =>
        request.Role == AgentRole.Implementer && request.Prompt.Contains("## Files with conflicts", StringComparison.Ordinal);

    private static void Write(string folder, string path, string text)
    {
        var file = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, Root);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput.Trim();
    }

    private async Task InitAsync(AutopilotConfig? config = null)
    {
        _git = new GitClient(Root);

        // Copied from a template built once per test host; this test writes only to its copy.
        var template = await Autopilot.TestSupport.RepoTemplates.GetAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            [".autopilot/tasks/001-a.md"] = "# A\nDo A.\n",
            [Shared] = "base\n",
        });
        Autopilot.TestSupport.RepoTemplates.CopyFolder(template, Root);

        _config = (config ?? new AutopilotConfig()) with
        {
            WritablePaths = ["src/**"],
            Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true, Branch = Integration, Verify = IntegrationVerifyModes.Always } },
        };
        _workspace = new Ws(Path.Combine(_dir, "ws"));
        _integration = new IntegrationService(_workspace, "demo", _git, _config, Worktrees, (_, _) => Task.FromResult((true, string.Empty)));
        await _integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None);
    }

    // What another task merged into the integration branch: the same file as this task, and one this task never touches.
    private async Task OtherTaskLandsAsync(string sharedText = "other\n")
    {
        var folder = Path.Combine(_dir, "other-" + Guid.NewGuid().ToString("N")[..6]);
        await GitAsync("worktree", "add", "--quiet", "--detach", folder, Integration);
        Write(folder, Shared, sharedText);
        Write(folder, "src/elsewhere.txt", "elsewhere\n");
        var commit = await _git.CommitAllAsync(folder, "another task");
        await GitAsync("update-ref", "refs/heads/" + Integration, commit!);
        await GitAsync("worktree", "remove", "--force", folder);
    }

    /// <summary>The pipeline as the pool runs it: its base is the integration branch. The first gate lets another task land.</summary>
    private AutopilotPipeline Pipeline(Func<AgentRunRequest, AgentRunResult>? implement = null, Func<AgentRunRequest, AgentRunResult>? triage = null, bool otherTaskLands = true, IReadOnlyList<string>? personNotes = null, IPublisher? publisher = null) =>
        new(new AutopilotPipelineOptions
        {
            PersonNotes = personNotes is null ? null : _ => personNotes,
            ProjectRoot = Root,
            Config = _config with { BaseBranch = Integration },
            WorkItems = new LocalWorkItemSource(Root),
            Runner = new Agent(request =>
            {
                if (request.Role == AgentRole.Triage)
                {
                    _triages++;
                    _requests.Add(request);
                    return triage?.Invoke(request) ?? Answer(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low" });
                }

                _requests.Add(request);
                if (request.Role != AgentRole.Implementer)
                {
                    return Approved();
                }

                if (implement is not null)
                {
                    return implement(request);
                }

                if (IsConflictRun(request))
                {
                    Write(request.WorkingDirectory, Shared, "other and task\n");
                }
                else
                {
                    Write(request.WorkingDirectory, Shared, "task\n");
                    Write(request.WorkingDirectory, "src/own.txt", "own\n");
                }

                return Implemented();
            }),
            Publisher = publisher ?? new LocalPublisher(Root),
            Git = _git,
            Facts = new Facts(async head =>
            {
                _gatedHeads.Add(head);
                if (otherTaskLands && _gatedHeads.Count == 1)
                {
                    await OtherTaskLandsAsync();
                }
            }),
            WorktreeRoot = Worktrees,
            RunSliceCommand = (_, _, _) => Task.FromResult(new SliceCommandResult(true, "ok")),
            Log = TextWriter.Null,
        });

    private PipelinePoolTasks Tasks(AutopilotPipeline pipeline) =>
        new(pipeline, new LocalWorkItemSource(Root), new TriageStore(Root), null, _git, _config, _integration);

    private PoolStateStore State => new(_workspace, "demo");

    private Task<PoolRunResult> RunPoolAsync(AutopilotPipeline pipeline, PoolConfig? pool = null)
    {
        var queue = new PoolService(_workspace, "demo");
        queue.Add(Id);
        return new PoolRunner(queue, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, ct) => pipeline.ImplementAsync(id, ct),
            new PoolRunOptions
            {
                Config = () => pool ?? new PoolConfig { Unattended = true },
                Master = new FakeMaster(),
                Tasks = Tasks(pipeline),
                State = State,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Events = new PoolRunEventStore(_workspace, "demo"),
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
                Jitter = () => 0,
            }).RunAsync(null, Path.Combine(_dir, "report"), CancellationToken.None).NotCrashedAsync();
    }

    private IReadOnlyList<AgentRunRequest> After(int count) => [.. _requests.Skip(count)];

    private static string ConflictSection(string prompt)
    {
        var start = prompt.IndexOf("## Files with conflicts", StringComparison.Ordinal);
        var end = prompt.IndexOf("\n## ", start + 4, StringComparison.Ordinal);
        return end < 0 ? prompt[start..] : prompt[start..end];
    }

    [Fact]
    public async Task A_gated_branch_that_conflicts_at_the_merge_gets_a_delta_attempt_and_keeps_its_text_triage_and_approval()
    {
        await InitAsync();
        var pipeline = Pipeline();
        await pipeline.TriageAsync(Id, CancellationToken.None);
        var text = await File.ReadAllTextAsync(TaskFile);

        var result = await RunPoolAsync(pipeline);

        // The task is done, its text is what the person wrote, and triage ran only once, before the pool.
        Assert.Equal(Id, Assert.Single(result.Done).WorkItemId);
        Assert.Equal(text, await File.ReadAllTextAsync(TaskFile));
        Assert.Equal(1, _triages);

        // Attempt 1: implementer and reviewer. Attempt 2, the delta attempt: the conflicts run and the reviewer, nothing else.
        var roles = _requests.Where(r => r.Role != AgentRole.Triage).ToList();
        Assert.Equal([AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer], roles.Select(r => r.Role));
        var resolve = roles[2];
        Assert.True(IsConflictRun(resolve));
        var named = ConflictSection(resolve.Prompt);
        Assert.Contains($"`{Shared}`", named, StringComparison.Ordinal);
        Assert.DoesNotContain("src/own.txt", named, StringComparison.Ordinal);
        Assert.DoesNotContain("src/elsewhere.txt", named, StringComparison.Ordinal);
        Assert.Equal(2, _gatedHeads.Count);
        var gated = _gatedHeads[0];
        Assert.Contains(gated[..12], resolve.Prompt, StringComparison.Ordinal);

        // The delta attempt started on the gated head and holds the integration branch.
        Assert.True(await _git.IsAncestorAsync(gated, _gatedHeads[1]));
        Assert.Equal("other and task", await GitAsync("show", $"{Integration}:{Shared}"));
        Assert.Equal("own", await GitAsync("show", $"{Integration}:src/own.txt"));
        Assert.Equal("elsewhere", await GitAsync("show", $"{Integration}:src/elsewhere.txt"));

        // The first reviewer read the whole change; the second only the diff since the gated head, in the conflicting file.
        Assert.Contains("src/own.txt", roles[1].Prompt, StringComparison.Ordinal);
        var delta = roles[3].Prompt;
        Assert.Contains(gated[..12], delta, StringComparison.Ordinal);
        Assert.Contains("+other and task", delta, StringComparison.Ordinal);
        Assert.DoesNotContain("src/own.txt", delta, StringComparison.Ordinal);
        Assert.DoesNotContain("src/elsewhere.txt", delta, StringComparison.Ordinal);

        // The gate ran on the new head and passed with the earlier approval and the delta approval as evidence.
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        var deltaEvidence = evidence.RootElement.GetProperty("delta");
        Assert.Equal(gated, deltaEvidence.GetProperty("gatedHead").GetString());
        Assert.False(deltaEvidence.GetProperty("fullReview").GetBoolean());
        Assert.Equal([Shared], deltaEvidence.GetProperty("files").EnumerateArray().Select(f => f.GetString()));
        var earlier = Assert.Single(deltaEvidence.GetProperty("earlier").EnumerateArray().ToList());
        Assert.Equal(gated, earlier.GetProperty("head").GetString());
        Assert.Equal("approve", earlier.GetProperty("review").GetProperty("verdict").GetString(), ignoreCase: true);
        Assert.Equal("approve", evidence.RootElement.GetProperty("review").GetProperty("verdict").GetString(), ignoreCase: true);
        using var gate = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, GateReport.FileName)));
        Assert.Contains("passed", gate.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // The pull request text names both rounds.
        var pullRequest = await File.ReadAllTextAsync(Path.Combine(RunFolder, "PULL_REQUEST.md"));
        Assert.Contains("## Review rounds", pullRequest, StringComparison.Ordinal);
        Assert.Contains($"the whole change at `{gated[..12]}`", pullRequest, StringComparison.Ordinal);
        Assert.Contains($"only the part since `{gated[..12]}`", pullRequest, StringComparison.Ordinal);
        Assert.Contains($"`{Shared}`", pullRequest, StringComparison.Ordinal);

        // The conflict is a pool event of the run and one run of the task's budget, not a failure.
        var note = Assert.Single(new PoolRunEventStore(_workspace, "demo").OfKind(PoolRunEvent.DeltaAttempt));
        Assert.Equal(Id, note.TaskId);
        Assert.Contains(Shared, note.Detail, StringComparison.Ordinal);
        Assert.Equal(2, TaskBudget.Of(State, new PoolBudgetConfig(), Id, DateTimeOffset.UtcNow).Runs);
        Assert.Equal(0, State.Failures(Id));
        Assert.Null(await GatedRecord.LoadAsync(RunFolder));
    }

    // ADR 0339: the base moves once more while the delta attempt works, and an agent resolves that conflict in front of the gate.
    [Fact]
    public async Task A_second_conflict_in_front_of_the_gate_of_a_delta_attempt_gets_the_full_review()
    {
        await InitAsync();
        var conflicts = 0;
        var pipeline = Pipeline(request =>
        {
            if (!IsConflictRun(request))
            {
                Write(request.WorkingDirectory, Shared, "task\n");
                Write(request.WorkingDirectory, "src/own.txt", "own\n");
            }
            else if (++conflicts == 1)
            {
                Write(request.WorkingDirectory, Shared, "other and task\n");
                OtherTaskLandsAsync("third\n").GetAwaiter().GetResult();
            }
            else
            {
                Write(request.WorkingDirectory, Shared, "other and task\n"); // The third task's line is dropped.
            }

            return Implemented();
        });
        await pipeline.TriageAsync(Id, CancellationToken.None);

        var result = await RunPoolAsync(pipeline);

        Assert.Single(result.Done);
        Assert.Equal(2, conflicts);
        var last = _requests.Last(r => r.Role == AgentRole.Reviewer).Prompt;
        Assert.Contains("## Diff", last, StringComparison.Ordinal);
        Assert.Contains("-third", last, StringComparison.Ordinal);
        Assert.Contains("src/own.txt", last, StringComparison.Ordinal);
    }

    private sealed class RefusingPublisher : IPublisher
    {
        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct) =>
            Task.FromResult(new PublishResult(false, string.Empty, "The pull request body holds a GitHub token, so nothing was published.", Refused: true));
    }

    [Fact]
    public async Task A_refused_pull_request_text_deletes_the_checkpoint_and_the_gated_record_so_no_stored_review_comes_back()
    {
        // ADR 0325: the gated record holds the approved review, whose note may quote the secret; a new attempt must write it again.
        await InitAsync();
        var pipeline = Pipeline(otherTaskLands: false, publisher: new RefusingPublisher());
        await pipeline.TriageAsync(Id, CancellationToken.None);

        var result = await pipeline.ImplementAsync(Id, CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.NotNull(result.PublishRefusedReason);
        Assert.Null(await RunCheckpoint.LoadAsync(RunFolder));
        Assert.Null(await GatedRecord.LoadAsync(RunFolder));
    }

    [Fact]
    public async Task A_delta_that_touches_a_risk_path_gets_the_full_review()
    {
        await InitAsync(new AutopilotConfig { RiskPaths = [Shared] });
        var pipeline = Pipeline();
        await pipeline.TriageAsync(Id, CancellationToken.None);

        var result = await RunPoolAsync(pipeline);

        Assert.Equal(Id, Assert.Single(result.Done).WorkItemId);
        var reviews = _requests.Where(r => r.Role == AgentRole.Reviewer).ToList();
        Assert.Equal(2, reviews.Count);
        // The whole change again, with the usual prompt: the file only this task wrote is in the diff.
        Assert.Contains("src/own.txt", reviews[1].Prompt, StringComparison.Ordinal);
        Assert.StartsWith("Review this change.", reviews[1].Prompt, StringComparison.Ordinal);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        var delta = evidence.RootElement.GetProperty("delta");
        Assert.True(delta.GetProperty("fullReview").GetBoolean());
        Assert.Contains(Shared, delta.GetProperty("why").GetString(), StringComparison.Ordinal);
        Assert.Contains("the whole change again", await File.ReadAllTextAsync(Path.Combine(RunFolder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_conflict_resolved_by_dropping_the_other_tasks_change_gets_the_full_review()
    {
        await InitAsync();
        // The agent "resolves" the conflict by writing this task's version again.
        var pipeline = Pipeline(implement: request =>
        {
            Write(request.WorkingDirectory, Shared, "task\n");
            Write(request.WorkingDirectory, "src/own.txt", "own\n");
            return Implemented();
        });
        await pipeline.TriageAsync(Id, CancellationToken.None);

        await RunPoolAsync(pipeline);

        var reviews = _requests.Where(r => r.Role == AgentRole.Reviewer).ToList();
        Assert.Equal(2, reviews.Count);
        Assert.StartsWith("Review this change.", reviews[1].Prompt, StringComparison.Ordinal);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        Assert.True(evidence.RootElement.GetProperty("delta").GetProperty("fullReview").GetBoolean());
        Assert.Contains("keeping only this task's version", evidence.RootElement.GetProperty("delta").GetProperty("why").GetString(), StringComparison.Ordinal);
    }

    // ---------- a person's edit of the task text after a passed gate ----------

    private static AgentRunResult Triaged(bool sameScope) =>
        Answer(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low", sameScope });

    // The change passes the gate and waits; then a person edits the task text and the pool takes the task again.
    private async Task<(AutopilotPipeline Pipeline, string Gated, int Before)> EditedAfterTheGateAsync(bool sameScope, bool changeNothing = false, IReadOnlyList<string>? personNotes = null)
    {
        await InitAsync();
        var pipeline = Pipeline(
            personNotes: personNotes,
            implement: request =>
            {
                if (request.Prompt.Contains("Do A. Call the file own.txt.", StringComparison.Ordinal))
                {
                    if (!changeNothing)
                    {
                        Write(request.WorkingDirectory, "src/edit.txt", "edit\n");
                    }
                }
                else
                {
                    Write(request.WorkingDirectory, Shared, "task\n");
                    Write(request.WorkingDirectory, "src/own.txt", "own\n");
                }

                return Implemented();
            },
            triage: request => Triaged(sameScope && request.Prompt.Contains(Prompts.PromptLibrary.GatedTextHeading, StringComparison.Ordinal)),
            otherTaskLands: false);
        await pipeline.TriageAsync(Id, CancellationToken.None);
        Assert.Equal(ImplementOutcome.Published, (await pipeline.ImplementAsync(Id, CancellationToken.None)).Outcome);
        var gated = _gatedHeads[0];
        await File.WriteAllTextAsync(TaskFile, "# A\nDo A. Call the file own.txt.\n");
        return (pipeline, gated, _requests.Count);
    }

    [Fact]
    public async Task A_small_edit_of_the_task_text_after_a_passed_gate_is_a_delta_attempt_when_triage_says_the_scope_is_the_same()
    {
        var (pipeline, gated, before) = await EditedAfterTheGateAsync(sameScope: true);

        var result = await RunPoolAsync(pipeline);

        Assert.Equal(Id, Assert.Single(result.Done).WorkItemId);
        var runs = After(before);
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer], runs.Select(r => r.Role));
        // Triage saw the text that had passed the gate, next to the edited one.
        Assert.Contains(Prompts.PromptLibrary.GatedTextHeading, runs[0].Prompt, StringComparison.Ordinal);
        Assert.Contains("Do A.\n", runs[0].Prompt.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        // The implementer works on top of the approved change and is told so.
        Assert.Contains($"passed review and the merge gate at commit `{gated[..12]}`", runs[1].Prompt, StringComparison.Ordinal);
        Assert.Contains("change only what the edit asks for", runs[1].Prompt, StringComparison.Ordinal);
        Assert.True(await _git.IsAncestorAsync(gated, _gatedHeads[1]));
        // The reviewer reads only the new part.
        Assert.StartsWith("Review the new part of this change.", runs[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("src/edit.txt", runs[2].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("src/own.txt", runs[2].Prompt.Replace("Call the file own.txt", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        var delta = evidence.RootElement.GetProperty("delta");
        Assert.Equal(gated, delta.GetProperty("gatedHead").GetString());
        Assert.Equal(["src/edit.txt"], delta.GetProperty("files").EnumerateArray().Select(f => f.GetString()));
        Assert.Contains("edited the task text", delta.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal("edit", await GitAsync("show", $"{Integration}:src/edit.txt"));
    }

    [Fact]
    public async Task An_edit_that_changes_the_scope_after_a_passed_gate_goes_the_full_way()
    {
        var (pipeline, _, before) = await EditedAfterTheGateAsync(sameScope: false);

        var result = await RunPoolAsync(pipeline);

        Assert.Equal(Id, Assert.Single(result.Done).WorkItemId);
        var runs = After(before);
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer], runs.Select(r => r.Role));
        Assert.Contains(Prompts.PromptLibrary.GatedTextHeading, runs[0].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("passed review and the merge gate", runs[1].Prompt, StringComparison.Ordinal);
        Assert.StartsWith("Review this change.", runs[2].Prompt, StringComparison.Ordinal);
        // ADR 0060: a text that changed scope starts clean, so the kept attempt's file is not on the branch.
        Assert.Contains("src/edit.txt", runs[2].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("src/own.txt", runs[2].Prompt, StringComparison.Ordinal);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        Assert.False(evidence.RootElement.TryGetProperty("delta", out _));
    }

    [Fact]
    public async Task A_branch_that_never_passed_the_gate_goes_the_full_way()
    {
        await InitAsync();
        var pipeline = Pipeline(otherTaskLands: false);
        await pipeline.TriageAsync(Id, CancellationToken.None);
        var tasks = Tasks(pipeline);

        // A task branch nobody gated, and an integration branch that conflicts with it.
        var worktree = Path.Combine(Worktrees, Id);
        await _git.AddWorktreeAsync(worktree, Branch, Integration);
        Write(worktree, Shared, "task\n");
        Write(worktree, "src/own.txt", "own\n");
        await _git.CommitAllAsync(worktree, "task work");
        await _git.RemoveWorktreeAsync(worktree);
        await OtherTaskLandsAsync();
        var merged = await tasks.IntegrateAsync(new ImplementResult(Id, ImplementOutcome.Published, "ok", Branch), CancellationToken.None);
        Assert.Equal([Shared], merged?.ConflictFiles);
        Assert.Null(await GatedRecord.LoadAsync(RunFolder));
        await tasks.PrepareRetryAsync(Id, CancellationToken.None);
        var before = _requests.Count;

        var result = await pipeline.ImplementAsync(Id, CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        // The conflicts run, then the implementer and a reviewer that reads the whole change: no delta.
        var roles = After(before);
        Assert.Equal([AgentRole.Implementer, AgentRole.Implementer, AgentRole.Reviewer], roles.Select(r => r.Role));
        Assert.StartsWith("Review this change.", roles[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("src/own.txt", roles[2].Prompt, StringComparison.Ordinal);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        Assert.False(evidence.RootElement.TryGetProperty("delta", out _));
    }

    [Fact]
    public async Task A_finished_draft_sent_back_with_a_comment_is_reworked_on_the_kept_change()
    {
        // Task 1323: the kept branch merges with the base without a conflict, so the run took the finished change as final.
        await InitAsync();
        var first = Pipeline(otherTaskLands: false);
        await first.TriageAsync(Id, CancellationToken.None);
        Assert.Equal(ImplementOutcome.Published, (await first.ImplementAsync(Id, CancellationToken.None)).Outcome);
        var gated = _gatedHeads[0];
        await Tasks(first).PrepareRetryAsync(Id, CancellationToken.None);
        var before = _requests.Count;
        // A review the pool died in left its head behind; a send-back must not let the reviewer read only the fix since it.
        await Autopilot.Core.Review.ReviewedHead.WriteAsync(RunFolder, gated);

        var second = Pipeline(
            implement: request =>
            {
                Write(request.WorkingDirectory, "src/rework.txt", "rework\n");
                return Implemented();
            },
            otherTaskLands: false,
            personNotes: ["Rename the helper as the person asked."]);
        var result = await second.ImplementAsync(Id, CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var runs = After(before);
        Assert.Equal([AgentRole.Implementer, AgentRole.Reviewer], runs.Select(r => r.Role));
        Assert.All(runs, r => Assert.Contains("Rename the helper as the person asked.", r.Prompt, StringComparison.Ordinal));
        Assert.Contains("src/own.txt", runs[1].Prompt, StringComparison.Ordinal);
        Assert.NotEqual(gated, _gatedHeads[^1]);
        Assert.True(await _git.IsAncestorAsync(gated, _gatedHeads[^1]));
    }

    [Fact]
    public async Task A_delta_with_nothing_changed_is_reviewed_in_full_when_a_person_sent_it_back()
    {
        // The earlier approval did not check the person's points, so "no reviewer needed" does not hold.
        var (pipeline, _, before) = await EditedAfterTheGateAsync(sameScope: true, changeNothing: true, personNotes: ["Check the edge case."]);

        await RunPoolAsync(pipeline);

        var review = After(before).Last(r => r.Role == AgentRole.Reviewer);
        Assert.StartsWith("Review this change.", review.Prompt, StringComparison.Ordinal);
        Assert.Contains("Check the edge case.", review.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approval_of_held_assertion_changes_is_no_send_back_when_the_pool_merge_conflicts()
    {
        // The approval is a comment of the person; it must not turn the delta attempt into a rework.
        var approval = new Autopilot.Core.Tasks.TaskComment(1, 1, "ihor", Autopilot.Core.Tasks.PersonNotes.ApprovalPrefix + " (head abc):\n\n- t.cs: `1` -> `2`", DateTimeOffset.UtcNow, false);
        var notes = Autopilot.Core.Tasks.PersonNotes.After([approval], null, "ihor");
        Assert.Empty(notes);
        await InitAsync();
        var pipeline = Pipeline(personNotes: notes);
        await pipeline.TriageAsync(Id, CancellationToken.None);

        var result = await RunPoolAsync(pipeline);

        Assert.Equal(Id, Assert.Single(result.Done).WorkItemId);
        var roles = _requests.Where(r => r.Role != AgentRole.Triage).ToList();
        Assert.Equal([AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer], roles.Select(r => r.Role));
        Assert.StartsWith("Review the new part of this change.", roles[3].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(Prompts.PromptLibrary.PersonNotesHeading, roles[2].Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gated_record_whose_head_is_not_on_the_kept_branch_is_dropped()
    {
        await InitAsync();
        var pipeline = Pipeline(otherTaskLands: false);
        await pipeline.TriageAsync(Id, CancellationToken.None);
        var first = await pipeline.ImplementAsync(Id, CancellationToken.None);
        Assert.Equal(ImplementOutcome.Published, first.Outcome);
        var record = await GatedRecord.LoadAsync(RunFolder);
        Assert.Equal(_gatedHeads[0], record?.GatedHead);

        // The record claims a conflict, but names a head the kept branch does not hold.
        var main = await GitAsync("rev-parse", "main");
        await (record! with { GatedHead = await GitAsync("commit-tree", main + "^{tree}", "-m", "unrelated"), Reason = new DeltaReason(DeltaReason.MergeConflict, [Shared], Integration) }).SaveAsync(RunFolder);
        await Tasks(pipeline).PrepareRetryAsync(Id, CancellationToken.None);
        var before = _requests.Count;

        var second = await pipeline.ImplementAsync(Id, CancellationToken.None);

        // The run goes on as any continued run does (here nothing is left to do); no review reads "only the new part".
        Assert.Equal(ImplementOutcome.Published, second.Outcome);
        Assert.DoesNotContain(After(before), r => r.Prompt.StartsWith("Review the new part", StringComparison.Ordinal));
        Assert.Null((await GatedRecord.LoadAsync(RunFolder))?.Reason);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RunFolder, "evidence.json")));
        Assert.False(evidence.RootElement.TryGetProperty("delta", out _));
    }
}
