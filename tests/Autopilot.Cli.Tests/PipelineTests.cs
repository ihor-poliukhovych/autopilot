using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

[Trait("Category", "E2E")]
public sealed class PipelineTests
{
    /// <summary>A well-formed blocking reviewer finding: file and line, a failing scenario, a fix.</summary>
    internal static readonly object NegativeCaseFinding = new
    {
        severity = "major",
        file = "tests/CalcTests.cs",
        line = 1,
        text = "add a negative case",
        scenario = "Add(-1, 1) is not tested, so a sign bug would pass.",
        fix = "Add a test that asserts Add(-1, 1) == 0.",
    };

    internal static readonly AutopilotConfig Config = new()
    {
        Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
        WritablePaths = ["src/**", "tests/**"],
    };

    /// <summary>Records what the gate would get and returns fixed test facts.</summary>
    private sealed class FakeFactsCollector : IGateFactsCollector
    {
        public List<(string Base, string Head, Evidence Evidence)> Calls { get; } = [];

        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            Calls.Add((baseCommit, headCommit, evidence));
            return Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
        }
    }

    internal static async Task<TestRepo> CreateProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        return repo;
    }

    /// <param name="reviewerAsksForChanges">Whether the first review asks for changes.</param>
    /// <param name="testFile">The content of tests/CalcTests.cs; the default is a comment, which declares no test class.</param>
    internal static FakeAgentRunner ScriptedRunner(bool reviewerAsksForChanges = true, string testFile = "// Add(2, 3) == 5\n") => new((request, call) =>
    {
        switch (request.Role)
        {
            case AgentRole.Triage:
                return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small and clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });

            case AgentRole.Implementer when call == 1:
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
                Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), testFile);
                return FakeAgentRunner.Answer(new { summary = "Added Calc.Add.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });

            case AgentRole.Implementer:
                File.AppendAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), "// Add(-1, 1) == 0\n");
                return FakeAgentRunner.Answer(new { summary = "Added Calc.Add and a negative case.", testsThatProveIt = new[] { "CalcTests.Add", "CalcTests.Negative" }, doubts = Array.Empty<string>() });

            case AgentRole.Reviewer when call == 1 && reviewerAsksForChanges:
                return FakeAgentRunner.Answer(new { verdict = "request-changes", findings = new[] { NegativeCaseFinding } });

            default:
                return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        }
    });

    private static AutopilotPipeline CreatePipeline(TestRepo repo, IAgentRunner runner, IGateFactsCollector facts, Func<GateInput, AutopilotConfig, GateDecision> gate,
        Func<AutopilotConfig, PipelineDefinition>? resolve = null) =>
        new(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = facts,
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = gate,
            ResolvePipeline = resolve ?? PipelineRegistry.Resolve,
        });

    /// <summary>The simple pipeline with the parameters of its review step replaced.</summary>
    private static Func<AutopilotConfig, PipelineDefinition> SimpleWithReview(Dictionary<string, string> parameters) => config =>
    {
        var simple = PipelineRegistry.Resolve(config);
        return simple with
        {
            Stages = [.. simple.Stages.Select(s => s with { Steps = [.. s.Steps.Select(st => st.Id == "review" ? st with { Parameters = parameters } : st)] })],
        };
    };

    private static GateDecision PassWhenApproved(GateInput input, AutopilotConfig config) =>
        input.Evidence.Review?.Verdict == ReviewVerdict.Approve
            ? new GateDecision(GateOutcome.Passed, [])
            : new GateDecision(GateOutcome.Rejected, [new GateFinding("evidence.review", "The reviewer did not approve.")]);

    [Fact]
    public async Task Two_concurrent_triages_of_one_task_never_share_a_worktree_the_second_is_refused_and_the_first_completes()
    {
        using var repo = await CreateProjectAsync();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var locks = new Autopilot.Core.Pool.TaskRunLock(new Autopilot.Core.Workspace.Workspace(workspaceFolder));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var triageRuns = 0;
            var runner = new FakeAgentRunner((request, _) =>
            {
                Interlocked.Increment(ref triageRuns);
                started.TrySetResult();
                // The fake runner answers synchronously, so it blocks here until the test releases it.
                Autopilot.TestSupport.Wait.ForAsync(release.Task, "the test to release the first triage").GetAwaiter().GetResult();
                return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
            });
            var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
            {
                ProjectRoot = repo.Root,
                Config = Config,
                WorkItems = new LocalWorkItemSource(repo.Root),
                Runner = runner,
                Publisher = new LocalPublisher(repo.Root),
                Git = repo.Git,
                Facts = new FakeFactsCollector(),
                WorktreeRoot = repo.WorktreeRoot,
                AcquireTriageLock = id => locks.AcquireTriage("demo", id, "triage"),
            });

            var first = Task.Run(() => pipeline.TriageAsync("001", CancellationToken.None));
            await Autopilot.TestSupport.Wait.ForAsync(started.Task, "the first triage to start");

            var second = await pipeline.TriageAsync("001", CancellationToken.None);

            var refused = Assert.Single(second);
            Assert.False(refused.Succeeded);
            Assert.Contains("already being worked on", refused.Error, StringComparison.Ordinal);
            Assert.Equal(1, triageRuns);
            Assert.NotNull(locks.TriageHolder("demo", "001"));

            release.SetResult();
            var firstResult = Assert.Single(await first);
            Assert.True(firstResult.Succeeded);
            Assert.Null(locks.TriageHolder("demo", "001"));

            // The lock is released: a later triage runs again.
            var third = Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None));
            Assert.True(third.Succeeded);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Triage_and_the_implementer_read_the_related_projects_the_reviewer_does_not()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner(reviewerAsksForChanges: false);
        var related = new Autopilot.Core.Git.RelatedRepository("backend", "its API contracts", Path.Combine(repo.WorktreeRoot, "..", "backend-copy"));
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new FakeFactsCollector(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = PassWhenApproved,
            PrepareRelated = (_, _) => Task.FromResult<IReadOnlyList<Autopilot.Core.Git.RelatedRepository>>([related]),
        });

        await pipeline.RunAsync(limit: null, CancellationToken.None);

        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer], runner.Requests.Select(r => r.Role));
        foreach (var request in runner.Requests.Where(r => r.Role is AgentRole.Triage or AgentRole.Implementer))
        {
            Assert.Equal([related.Folder], request.ReadOnlyFolders);
            Assert.Contains("## Related repositories", request.Prompt);
            Assert.Contains("backend (its API contracts): " + related.Folder, request.Prompt);
        }

        var reviewer = runner.Requests[2];
        Assert.Null(reviewer.ReadOnlyFolders);
        Assert.DoesNotContain("## Related repositories", reviewer.Prompt);
    }

    [Fact]
    public async Task A_project_without_related_projects_gets_no_section_and_no_read_only_folder()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner(reviewerAsksForChanges: false);
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);

        await pipeline.RunAsync(limit: null, CancellationToken.None);

        Assert.All(runner.Requests, r =>
        {
            Assert.Null(r.ReadOnlyFolders);
            Assert.DoesNotContain("## Related repositories", r.Prompt);
        });
    }

    [Fact]
    public async Task Full_run_with_one_review_round_publishes_a_draft()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner();
        var facts = new FakeFactsCollector();
        var pipeline = CreatePipeline(repo, runner, facts, PassWhenApproved);

        var summary = await pipeline.RunAsync(limit: null, CancellationToken.None);

        var triage = Assert.Single(summary.Triage);
        Assert.Equal(TriageLabel.AgentReady, triage.Triage?.Label);
        var result = Assert.Single(summary.Implemented);
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal("autopilot/001", result.BranchName);

        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        Assert.Equal(runFolder, result.Location);
        var pr = File.ReadAllText(Path.Combine(runFolder, "PULL_REQUEST.md"));
        Assert.Contains("Added Calc.Add and a negative case.", pr);
        Assert.Contains("+// Add(-1, 1) == 0", File.ReadAllText(Path.Combine(runFolder, "change.patch")));

        // Five agent runs, each with its own numbered folder and a line in runs.jsonl.
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer], runner.Requests.Select(r => r.Role));
        Assert.Equal(
            ["1-triage", "2-implementer", "3-reviewer", "4-implementer", "5-reviewer"],
            Directory.GetDirectories(runFolder).Select(Path.GetFileName).Order());
        var lines = File.ReadAllLines(Path.Combine(runFolder, "runs.jsonl"));
        Assert.Equal(5, lines.Length);
        Assert.Contains("\"role\":\"reviewer\"", lines[2]);
        Assert.Contains("\"model\":\"test-model\"", lines[2]);
        Assert.Contains("\"turns\":3", lines[2]);

        // The agent works outside the project, with the configured writable paths.
        var implementer = runner.Requests[1];
        Assert.Equal(Config.RiskPaths, implementer.ProtectedPaths);
        Assert.Equal(Path.Combine(repo.WorktreeRoot, "001"), implementer.WorkingDirectory);
        Assert.Equal(Config.WritablePaths, implementer.WritablePaths);
        Assert.NotNull(implementer.OutputJsonSchema);
        Assert.StartsWith(runFolder, implementer.RunDirectory);
        Assert.Contains("+public static class Calc { public static int Add", runner.Requests[2].Prompt);
        Assert.Contains("add a negative case", runner.Requests[3].Prompt);

        // The gate saw the final self-review and the approving review.
        var gateCall = Assert.Single(facts.Calls);
        Assert.Equal("Added Calc.Add and a negative case.", gateCall.Evidence.SelfReview?.Summary);
        Assert.Equal(ReviewVerdict.Approve, gateCall.Evidence.Review?.Verdict);
        Assert.Equal(await repo.Git.GetCommitAsync("main"), gateCall.Base);
        Assert.Equal(await repo.Git.GetCommitAsync("autopilot/001"), gateCall.Head);

        // Branch kept with two harness commits, worktrees gone.
        Assert.Equal("2", (await repo.GitAsync("rev-list", "--count", "main..autopilot/001")).Trim());
        Assert.False(Directory.Exists(Path.Combine(repo.WorktreeRoot, "001")));
        Assert.False(Directory.Exists(Path.Combine(repo.WorktreeRoot, AutopilotPipeline.TriageWorktreeName)));
        Assert.Single((await repo.GitAsync("worktree", "list", "--porcelain")).Split('\n'), l => l.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_step_of_a_run_is_stored_with_its_role_round_tokens_and_cost()
    {
        using var repo = await CreateProjectAsync();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            var pipeline = CreatePipeline(repo, ScriptedRunner(), new FakeFactsCollector(), PassWhenApproved);
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store);

            await pipeline.RunAsync(limit: null, CancellationToken.None);

            var runs = store.ForTask("001").Where(r => r.Role != Autopilot.Core.Runs.AgentRunRoles.Spec).ToList(); // the Spec step is skipped for this task
            Assert.Equal(
                ["triage", "builder round 1", "reviewer round 1", "builder round 2", "reviewer round 2", "approve", "draft-pr"],
                runs.Select(r => r.Name));
            Assert.All(runs, r => Assert.NotNull(r.EndedAt));
            Assert.All(runs, r => Assert.True(r.Succeeded));
            Assert.All(runs.Take(5), r => Assert.Equal(new TokenUsage(100, 50, 10, 5), r.Usage));
            Assert.All(runs.Take(5), r => Assert.Equal("test-model", r.Model));
            Assert.Equal(0m, runs[5].CostUsd);
            Assert.Equal(TokenUsage.Zero, runs[6].Usage);
            Assert.Equal(new TokenUsage(500, 250, 50, 25), Autopilot.Core.Runs.AgentRunStore.Total(runs).Usage);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_step_stores_the_usage_and_context_the_agent_reported_and_a_step_without_usage_is_stored_as_unknown_not_zero()
    {
        using var repo = await CreateProjectAsync();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            var scripted = ScriptedRunner();
            // Reviewers report usage with a context size; implementers report nothing; triage reports usage without a context size.
            var runner = new FakeAgentRunner((request, call) =>
            {
                var result = scripted.RunAsync(request, CancellationToken.None).GetAwaiter().GetResult();
                return request.Role switch
                {
                    AgentRole.Reviewer => result with { Usage = new TokenUsage(7, 3, 2, 1), ContextTokens = 48_000 },
                    AgentRole.Implementer => result with { Usage = TokenUsage.Zero },
                    _ => result,
                };
            });
            var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store);

            await pipeline.RunAsync(limit: null, CancellationToken.None);

            var runs = store.ForTask("001");
            var reviews = runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Reviewer).ToList();
            Assert.Equal(2, reviews.Count);
            Assert.All(reviews, r =>
            {
                Assert.True(r.UsageKnown);
                Assert.Equal(new TokenUsage(7, 3, 2, 1), r.Usage);
                Assert.Equal(48_000, r.ContextTokens);
            });
            var triage = Assert.Single(runs, r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Triage);
            Assert.True(triage.UsageKnown);
            Assert.Equal(new TokenUsage(100, 50, 10, 5), triage.Usage);
            Assert.Null(triage.ContextTokens);

            var implementers = runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Builder).ToList();
            Assert.Equal(2, implementers.Count);
            Assert.All(implementers, r => { Assert.False(r.UsageKnown); Assert.True(r.UsageUnknown); Assert.Null(r.ContextTokens); });

            var totals = Autopilot.Core.Runs.AgentRunStore.Total(runs);
            Assert.Equal(2, totals.RunsWithUnknownUsage);
            Assert.Equal(new TokenUsage(100 + 14, 50 + 6, 10 + 4, 5 + 2), totals.Usage);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A collector that runs one "command" through the gate's progress, as the real one does.</summary>
    private sealed class ProgressFacts : IGateFactsCollector
    {
        public string? FileDuringCommand { get; private set; }

        public string? RunFolder { get; set; }

        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            var progress = Autopilot.Core.Facts.GateProgress.Current!;
            var started = progress.Started("gate-head", "test", "dotnet test", TimeSpan.FromMinutes(120));
            // The line is in the run folder while the command still runs, not only after the gate.
            FileDuringCommand = File.ReadAllText(Path.Combine(RunFolder!, "gate-progress.txt"));
            progress.Ended("gate-head", "test", started, "ended with exit code 0");
            return Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
        }
    }

    [Fact]
    public async Task The_gate_appends_its_commands_to_the_run_folder_as_it_goes_and_reports_the_step()
    {
        using var repo = await CreateProjectAsync();
        var facts = new ProgressFacts { RunFolder = ProjectPaths.RunFolder(repo.Root, "001") };
        var pipeline = CreatePipeline(repo, ScriptedRunner(reviewerAsksForChanges: false), facts, PassWhenApproved);
        var steps = new List<(string Id, Autopilot.Core.Facts.GateStepNote? Note)>();
        pipeline.StepReporter = (id, note) => steps.Add((id, note));

        await pipeline.TriageAsync("001", CancellationToken.None);
        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Contains("gate-head test started (limit 120 min): dotnet test", facts.FileDuringCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("ended with exit code", facts.FileDuringCommand, StringComparison.Ordinal);
        var written = File.ReadAllText(Path.Combine(facts.RunFolder!, "gate-progress.txt"));
        Assert.Contains("gate started on", written, StringComparison.Ordinal);
        Assert.Contains("gate-head test ended with exit code 0 after 0 min", written, StringComparison.Ordinal);
        Assert.Contains(steps, s => s.Id == "001" && s.Note is { Name: "test", LimitMinutes: 120 });
        Assert.Null(steps[^1].Note);
    }

    [Fact]
    public async Task Rejected_change_writes_REJECTED_md_and_keeps_the_branch()
    {
        using var repo = await CreateProjectAsync();
        var pipeline = CreatePipeline(repo, ScriptedRunner(reviewerAsksForChanges: false), new FakeFactsCollector(),
            (_, _) => new GateDecision(GateOutcome.Rejected, [new GateFinding("files.max", "Too many files changed."), new GateFinding("risk.path", "Touches auth.", HighRisk: true)]));

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        var rejected = File.ReadAllText(Path.Combine(runFolder, "REJECTED.md"));
        Assert.Contains("[files.max] Too many files changed.", rejected);
        Assert.Contains("(high risk)", rejected);
        Assert.False(File.Exists(Path.Combine(runFolder, "PULL_REQUEST.md")));
        Assert.True(File.Exists(Path.Combine(runFolder, "gate.json")));
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/001"));
        Assert.False(Directory.Exists(Path.Combine(repo.WorktreeRoot, "001")));
        Assert.Equal(3, File.ReadAllLines(Path.Combine(runFolder, "runs.jsonl")).Length);
    }

    [Fact]
    public async Task Implement_requires_agent_ready_triage()
    {
        using var repo = await CreateProjectAsync();
        var runner = new FakeAgentRunner((r, _) => FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which rounding rule?", acceptanceCriteria = Array.Empty<string>(), risk = "medium" }));
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);

        var before = await pipeline.ImplementAsync("001", CancellationToken.None);
        await pipeline.TriageAsync(null, CancellationToken.None);
        var after = await pipeline.ImplementAsync("001", CancellationToken.None);
        var missing = await pipeline.ImplementAsync("404", CancellationToken.None);

        Assert.Equal(ImplementOutcome.NotReady, before.Outcome);
        Assert.Contains("autopilot triage 001", before.Message);
        Assert.Equal(ImplementOutcome.NotReady, after.Outcome);
        Assert.Contains("Which rounding rule?", after.Message);
        Assert.Equal(ImplementOutcome.NotFound, missing.Outcome);
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/001"));
        Assert.Contains("needs-human", File.ReadAllText(repo.Root + "/.autopilot/out/triage/001.md"));
    }

    [Fact]
    public void A_definition_with_an_unknown_step_id_is_rejected_naming_the_step_and_the_pipeline()
    {
        var custom = new PipelineDefinition("custom", "Custom", "x", [new("a", "A", [new("triage", "Triage"), new("teleport", "Teleport")])]);

        var ex = Assert.Throws<PipelineDefinitionException>(() => AutopilotPipeline.ValidateDefinition(custom));

        Assert.Contains("\"teleport\"", ex.Message);
        Assert.Contains("\"custom\"", ex.Message);
        // Every built-in pipeline only uses implemented steps (issue 473).
        AutopilotPipeline.ValidateDefinition(PipelineRegistry.Get(PipelineRegistry.Simple));
        AutopilotPipeline.ValidateDefinition(PipelineRegistry.Get(PipelineRegistry.Full));
    }

    [Fact]
    public async Task The_runner_rejects_a_chosen_definition_with_an_unknown_step_id_before_any_work_starts()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner();
        var custom = new PipelineDefinition("custom", "Custom", "x", [new("a", "A", [new("triage", "Triage"), new("teleport", "Teleport")])]);
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved, _ => custom);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Contains("\"teleport\"", result.Message);
        Assert.Contains("\"custom\"", result.Message);
        Assert.Empty(runner.Requests);
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/001"));
    }

    [Fact]
    public async Task Review_step_with_rounds_1_skips_the_second_implementer_round_and_review()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner();
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved,
            SimpleWithReview(new Dictionary<string, string> { ["rounds"] = "1", ["reviewerDepth"] = "standard" }));

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        // The reviewer asked for changes, but the review step has one round: no fixes there. The gate then gives one fix round (task 641)
        // and the reviewer reads the change again.
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer], runner.Requests.Select(r => r.Role));
    }

    [Fact]
    public async Task Review_step_with_rounds_2_runs_the_second_implementer_round_and_review()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner();
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved,
            SimpleWithReview(new Dictionary<string, string> { ["rounds"] = "2" }));

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer], runner.Requests.Select(r => r.Role));
    }

    [Fact]
    public async Task A_run_whose_only_open_finding_is_on_a_risk_path_ends_as_needs_a_person_and_is_not_rejected_after_rounds()
    {
        // ADR 0208: the missing migration can only be fixed under a risk path, which the tool policy blocks.
        using var repo = await CreateProjectAsync();
        List<AgentRole> roles = [];
        var runner = new FakeAgentRunner((request, _) =>
        {
            roles.Add(request.Role);
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
                case AgentRole.Implementer:
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { int Added; }\n");
                    return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
                default:
                    return FakeAgentRunner.Answer(new
                    {
                        verdict = "request-changes",
                        findings = new object[]
                        {
                            new
                            {
                                severity = "major",
                                file = "src/Data/Migrations/001_Add.cs",
                                line = 1,
                                text = "the additive migration for the new column is missing",
                                scenario = "An existing database has no Added column, so the app fails at start.",
                                fix = "Add the migration.",
                            },
                        },
                        notes = Array.Empty<string>(),
                    });
            }
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config with { RiskPaths = ["**/Migrations/**"] },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new FakeFactsCollector(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = PassWhenApproved,
            Log = TextWriter.Null,
        });

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.NotNull(result.PersonReason);
        Assert.Contains("a person must make that change", result.PersonReason, StringComparison.Ordinal);
        Assert.Contains("the additive migration for the new column is missing", result.PersonReason, StringComparison.Ordinal);
        Assert.DoesNotContain("did not change the branch", result.PersonReason, StringComparison.Ordinal);
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer], roles);
    }

    [Theory]
    [InlineData("deep", true)]
    [InlineData("standard", false)]
    public async Task Review_step_passes_the_reviewer_depth_to_the_reviewer_prompt(string depth, bool expectDeepText)
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner(reviewerAsksForChanges: false);
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved,
            SimpleWithReview(new Dictionary<string, string> { ["rounds"] = "1", ["reviewerDepth"] = depth }));

        await pipeline.TriageAsync("001", CancellationToken.None);
        await pipeline.ImplementAsync("001", CancellationToken.None);

        var reviewer = Assert.Single(runner.Requests, r => r.Role == AgentRole.Reviewer);
        Assert.Equal(expectDeepText, reviewer.Prompt.Contains("Review in depth", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Existing_branch_is_not_overwritten_and_run_skips_it()
    {
        using var repo = await CreateProjectAsync();
        await repo.GitAsync("branch", "autopilot/001", "main");
        var runner = ScriptedRunner();
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);

        var summary = await pipeline.RunAsync(null, CancellationToken.None);
        var direct = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Empty(summary.Implemented);
        Assert.Contains(summary.Skipped, s => s.Contains("already exists", StringComparison.Ordinal));
        Assert.Equal(ImplementOutcome.Failed, direct.Outcome);
        Assert.Contains("git branch -D autopilot/001", direct.Message);
        Assert.DoesNotContain(runner.Requests, r => r.Role == AgentRole.Implementer);
    }

    [Fact]
    public async Task Implementer_without_changes_is_rejected()
    {
        using var repo = await CreateProjectAsync();
        var runner = new FakeAgentRunner((request, _) => request.Role == AgentRole.Triage
            ? FakeAgentRunner.Answer(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "x" }, risk = "low" })
            : FakeAgentRunner.Answer(new { summary = "Nothing to do.", testsThatProveIt = Array.Empty<string>(), doubts = Array.Empty<string>() }));
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("no changes", result.Message);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "REJECTED.md")));
    }

    [Fact]
    public async Task Runner_exception_is_reported_not_thrown()
    {
        using var repo = await CreateProjectAsync();
        var runner = new FakeAgentRunner((_, _) => throw new NotImplementedException("runner not built"));
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);

        var results = await pipeline.TriageAsync(null, CancellationToken.None);

        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Contains("runner not built", result.Error);
    }

    [Fact]
    public async Task Implement_refuses_when_the_work_item_changed_after_triage()
    {
        using var repo = await CreateProjectAsync();
        var runner = ScriptedRunner();
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);
        await pipeline.TriageAsync("001", CancellationToken.None);

        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a * b.\n");
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.NotReady, result.Outcome);
        Assert.Contains("changed since it was triaged", result.Message);
        Assert.Contains("autopilot triage 001", result.Message);
        Assert.DoesNotContain(runner.Requests, r => r.Role == AgentRole.Implementer);
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/001"));
    }

    [Fact]
    public async Task Triage_record_stores_a_hash_of_title_and_body()
    {
        using var repo = await CreateProjectAsync();
        var pipeline = CreatePipeline(repo, ScriptedRunner(), new FakeFactsCollector(), PassWhenApproved);
        await pipeline.TriageAsync("001", CancellationToken.None);

        var record = await new TriageStore(repo.Root).LoadRecordAsync("001", CancellationToken.None);
        var item = await new LocalWorkItemSource(repo.Root).GetAsync("001", CancellationToken.None);

        Assert.NotNull(record?.TextHash);
        Assert.Equal(TriageStore.TextHash(item!), record!.TextHash);
        Assert.Equal(64, record.TextHash!.Length);
        Assert.NotEqual(TriageStore.TextHash(item! with { Body = item.Body + "!" }), record.TextHash);
    }

    [Fact]
    public async Task Invalid_ids_are_reported_and_skipped_without_stopping_the_run()
    {
        using var repo = await CreateProjectAsync();
        repo.Write(".autopilot/tasks/bad id.md", "# Bad\nbody\n");
        repo.Write(".autopilot/tasks/_hidden.md", "# Hidden\nbody\n");
        var runner = ScriptedRunner(reviewerAsksForChanges: false);
        var pipeline = CreatePipeline(repo, runner, new FakeFactsCollector(), PassWhenApproved);

        var summary = await pipeline.RunAsync(null, CancellationToken.None);

        Assert.Equal(3, summary.Triage.Count);
        Assert.Contains(summary.Triage, t => t.WorkItemId == "bad id" && t.Error!.Contains("not valid", StringComparison.Ordinal));
        Assert.Contains(summary.Triage, t => t.WorkItemId == "_hidden" && t.Error!.Contains("not valid", StringComparison.Ordinal));
        Assert.Equal(ImplementOutcome.Published, Assert.Single(summary.Implemented).Outcome);
        Assert.Equal(1, runner.Requests.Count(r => r.Role == AgentRole.Triage));

        var direct = await pipeline.ImplementAsync("../x", CancellationToken.None);
        Assert.Equal(ImplementOutcome.Failed, direct.Outcome);
        Assert.Contains("not valid", direct.Message);
        var triageOne = Assert.Single(await pipeline.TriageAsync("a/b", CancellationToken.None));
        Assert.Contains("not valid", triageOne.Error);
    }
}

public sealed class WorkItemIdTests
{
    [Theory]
    [InlineData("001")]
    [InlineData("fix-404")]
    [InlineData("Bug_12")]
    [InlineData("a")]
    public void Valid_ids(string id) => Assert.True(ProjectPaths.IsValidId(id));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("_triage")]
    [InlineData(".hidden")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("@triage")]
    [InlineData("café")]
    [InlineData("a.b")]
    public void Invalid_ids(string? id) => Assert.False(ProjectPaths.IsValidId(id));

    [Fact]
    public void Ids_are_at_most_64_characters()
    {
        Assert.True(ProjectPaths.IsValidId(new string('a', 64)));
        Assert.False(ProjectPaths.IsValidId(new string('a', 65)));
    }

    [Fact]
    public void Internal_worktree_names_cannot_be_ids()
    {
        Assert.False(ProjectPaths.IsValidId(AutopilotPipeline.TriageWorktreeName));
        Assert.False(ProjectPaths.IsValidId(GateFactsCollector.InternalName("001", "gate-base")));
    }
}
