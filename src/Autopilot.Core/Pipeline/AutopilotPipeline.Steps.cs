using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Paths;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Pipeline;

/// <summary>The chosen pipeline definition cannot run: a step id has no implemented step, or the pipeline is not available yet.</summary>
public sealed class PipelineDefinitionException(string message) : Exception(message);

/// <summary>What the steps of one run share. A step reads what earlier steps left and leaves its own result.</summary>
internal sealed class StepRun(WorkItem item)
{
    public WorkItem Item { get; set; } = item;
    public string Id => Item.Id;
    public TriageResult Triage { get; set; } = null!;
    public string Branch { get; set; } = string.Empty;
    public string BaseCommit { get; set; } = string.Empty;
    public string Worktree { get; set; } = string.Empty;
    public string RunFolder { get; set; } = string.Empty;
    public ProjectContext Context { get; set; } = ProjectContext.Empty;
    public PromptLibrary.RetryContinuation? Retry { get; set; }

    /// <summary>Set when an interrupted run had finished the implementer's change, and that change is on the branch.</summary>
    public RunCheckpoint? Resumed { get; set; }

    /// <summary>Set when this run is a delta attempt on a head that passed the gate (ADR 0056).</summary>
    public DeltaRun? Delta { get; set; }

    /// <summary>True when the reviewer gave no verdict, so a rejection says nothing about the change.</summary>
    public bool ReviewerFailed { get; set; }

    /// <summary>
    /// The self-review of the latest implementer round. The proof of the change (ADR 0159) outlives the round: a new answer
    /// with a proof replaces the older one, a new answer without one keeps it. The proof images are copied into the run
    /// folder at once, so a temp cleanup or a restart does not lose them.
    /// </summary>
    public SelfReview? SelfReview
    {
        get => _selfReview;
        set
        {
            if (value is not null)
            {
                var proof = value.Proof ?? _selfReview?.Proof;
                if (value.Proof is not null && RunFolder.Length > 0)
                {
                    proof = Local.ProofSection.Keep(value.Proof, RunFolder);
                }

                value = proof is null && value.Proof is null ? value : value with { Proof = proof };
            }

            _selfReview = value;
        }
    }

    private SelfReview? _selfReview;
    public ReviewResult? Review { get; set; }

    /// <summary>The advisory second opinion. Null when it did not run or gave no answer.</summary>
    public SecondOpinion? SecondOpinion { get; set; }
    /// <summary>Set when a required second opinion did not run or could not be read (ADR 0247); cleared when a retry runs.</summary>
    public SecondOpinionNotRun? SecondOpinionNotRun { get; set; }
    public bool SecondOpinionRetried { get; set; }
    public int ReviewRound { get; set; } = 1;

    /// <summary>Fix rounds started so far in this run, by the review step and the gate together (see <see cref="FixRoundCap"/>).</summary>
    public int FixRoundsUsed { get; set; }

    /// <summary>The open findings an unchanged fix round was already rerun for (ADR 0239): one rerun each.</summary>
    public HashSet<string> RerunFindings { get; } = [];

    /// <summary>The depth the review step asked the reviewer for; a review after a fix round at the gate uses the same.</summary>
    public string ReviewerDepth { get; set; } = "standard";
    public Evidence? Evidence { get; set; }
    public GateDecision? Decision { get; set; }
    public GateReport? Report { get; set; }
    public string Diff { get; set; } = string.Empty;
    public string HeadCommit { get; set; } = string.Empty;

    /// <summary>The red test files as they were after the red-test step. Null when that step left none.</summary>
    public RedTestSnapshot? RedTests { get; set; }

    /// <summary>
    /// True when a review round of a split review (the "round" parameter, as in "full") ended with a fix round that no
    /// reviewer has read yet: the next review round reads it.
    /// </summary>
    public bool ReviewFixUnread { get; set; }

    /// <summary>The published result the pool-branch step handed off; the recheck step ends the run with it.</summary>
    public ImplementResult? Published { get; set; }
}

/// <summary>One step of a pipeline. It returns a result to stop the run, or null to go on with the next step.</summary>
internal interface IPipelineStep
{
    /// <summary>True when the step works in the task's worktree (the runner creates it before the first such step).</summary>
    bool NeedsWorktree { get; }

    Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct);
}

public sealed partial class AutopilotPipeline
{
    // The registry: one entry per step id. A new step is one class below plus one line here.
    private static readonly (string Id, Func<AutopilotPipeline, IPipelineStep> Create)[] StepClasses =
    [
        ("triage", p => new TriageStep(p)),
        (SpecStepId, p => new SpecStep(p)),
        (RedTestPlan.StepId, p => new RedTestStep(p)),
        ("code", p => new CodeStep(p)),
        (FixStepId, p => new CodeStep(p, fix: true)),
        (GreenTestStepId, p => new GreenTestStep(p)),
        (GoalCheckStepId, p => new GoalCheckStep(p)),
        ("review", p => new ReviewStep(p)),
        (ReviewRound1StepId, p => new ReviewStep(p)),
        (ReviewRound2StepId, p => new ReviewStep(p)),
        (PipelineRegistry.GateStepId, p => new GateStep(p)),
        ("draft-pr", p => new PublishStep(p)),
        (PoolBranchStepId, p => new PublishStep(p, handOff: true)),
        (RecheckStepId, p => new RecheckStep(p)),
    ];

    /// <summary>The two review rounds of the "full" pipeline: each is the review step with its "round" parameter (ADR 0152).</summary>
    public const string ReviewRound1StepId = "review-1";

    public const string ReviewRound2StepId = "review-2";

    /// <summary>
    /// The hand-off to the pool (ADR 0152): publishes the task branch as the draft-pr step does. The pool merges the
    /// published branch into its integration branch, as it does for "simple".
    /// </summary>
    public const string PoolBranchStepId = "pool-branch";

    /// <summary>The last step of "full": ends the run with the published result; the pool checks the merge result after the merge.</summary>
    public const string RecheckStepId = "recheck";

    /// <summary>The ids of the fix and green-test sub-steps of the test-first stage; they are also the roles of their stored steps.</summary>
    public const string FixStepId = "fix";

    public const string GreenTestStepId = "green-test";

    private static string MissingSnapshotMessage(string step) =>
        $"The {step} step cannot run: the red test step left no snapshot of the red tests ({RedTestSnapshot.FileName} in the run folder), so a weakened test could not be detected.";

    private AutopilotPipelineOptions Options => options;

    /// <summary>The step ids that have an implementation.</summary>
    public static IReadOnlyList<string> ImplementedStepIds { get; } = [.. StepClasses.Select(s => s.Id)];

    /// <summary>
    /// Checks that every step of the definition has an implementation. Throws <see cref="PipelineDefinitionException"/>
    /// naming the step and the pipeline. Only the project's chosen definition is checked, not the others.
    /// </summary>
    public static void ValidateDefinition(PipelineDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var unknown = definition.Steps.FirstOrDefault(s => !ImplementedStepIds.Contains(s.Id, StringComparer.Ordinal));
        if (unknown is null)
        {
            return;
        }

        if (PipelineRegistry.Find(definition.Id) is not null)
        {
            throw new PipelineDefinitionException(
                $"The pipeline \"{definition.Id}\" cannot run yet: its steps are not implemented yet (first missing: step \"{unknown.Id}\"). " +
                $"Set \"pipeline\" to \"{PipelineRegistry.DefaultId}\" in .autopilot/autopilot.json.");
        }

        throw new PipelineDefinitionException(
            $"The pipeline \"{definition.Id}\" has an unknown step \"{unknown.Id}\". Known steps: {string.Join(", ", ImplementedStepIds)}.");
    }

    /// <summary>The steps of the definition, in order, each with its definition (parameters).</summary>
    private List<(IPipelineStep Step, PipelineStep Definition)> LoadSteps(PipelineDefinition definition)
    {
        ValidateDefinition(definition);
        return [.. definition.Steps.Select(s => (StepClasses.First(c => c.Id == s.Id).Create(this), s))];
    }

    /// <summary>
    /// Counts one fix round against the run's cap. False (after logging "round cap (N)" and writing it to the last record of
    /// review-rounds.json, when that file exists) when the cap is reached: no more fix rounds start.
    /// </summary>
    private async Task<bool> TryTakeFixRoundAsync(StepRun run, CancellationToken ct)
    {
        var cap = Math.Max(0, options.MaxFixRounds);
        if (run.FixRoundsUsed >= cap)
        {
            Write($"{run.Id}: no more fix rounds: {FixRoundCap.Reason(cap)}");
            await FixRoundCap.WriteReasonAsync(run.RunFolder, cap, ct).ConfigureAwait(false);
            return false;
        }

        run.FixRoundsUsed++;
        return true;
    }

    /// <summary>
    /// Says in the run log, and stores as a step of its own, how long the gate waited for another task's build and test of
    /// the same base (ADR 0052). That time is not the gate's work and does not count against the task's hours.
    /// </summary>
    private void RecordGateWait(string id, TestFacts tests)
    {
        if (tests.Waited <= TimeSpan.Zero || tests.WaitStarted is not { } started)
        {
            return;
        }

        Write($"{id}: the gate waited {GateFactsCollector.WaitText(tests.Waited)} for another task's build and test of the same base; that is waiting, not the gate's own time");
        AgentRunRecorder?.RecordWait(id, Runs.AgentRunRoles.ApproveWait, started, started + tests.Waited);
        try
        {
            GateWaited?.Invoke(id, started, tests.Waited);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"{id}: the gate's waiting time could not be stored: {ex.Message}");
        }
    }

    private static int IntParameter(PipelineStep step, string name, int fallback) =>
        step.Parameters.TryGetValue(name, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;

    /// <summary>Checks the stored triage: the work item must be triaged, unchanged since, and agent-ready.</summary>
    private sealed class TriageStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => false;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var record = await p._triageStore.LoadRecordAsync(id, ct).ConfigureAwait(false);
            var triage = record?.Result;
            if (triage is null)
            {
                return new ImplementResult(id, ImplementOutcome.NotReady, $"Work item {id} has no triage yet. Run 'autopilot triage {id}' first.");
            }

            // Triage decided on one text; an edited work item needs a new decision.
            if (!string.Equals(record!.TextHash, TriageStore.TextHash(run.Item), StringComparison.Ordinal))
            {
                return new ImplementResult(id, ImplementOutcome.NotReady, Autopilot.Core.Triage.StaleTriageText.Message(id));
            }

            if (triage.Label != TriageLabel.AgentReady)
            {
                return new ImplementResult(id, ImplementOutcome.NotReady, $"Triage marked {id} as needs-human: {triage.Reason}");
            }

            run.Triage = triage;
            return null;
        }
    }

    /// <summary>
    /// Test first, step 1: before the implementer, an agent that may write only inside the test paths turns each acceptance
    /// criterion into a test. The step is stored as the sub-step "Red Test" of Implement. It is skipped, with the reason stored,
    /// when there is nothing to test (see <see cref="RedTestPlan.SkipReason"/>); a write outside the test paths fails it.
    /// The harness then keeps the content of the test files the step wrote as the red snapshot in the run folder, where the
    /// fix and green-test steps read it (an empty snapshot when the step wrote or needed no test: nothing to keep fixed).
    /// </summary>
    private sealed class RedTestStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var skip = RedTestPlan.SkipReason(p._config, run.Triage, run.Retry is not null);
            if (skip is not null)
            {
                p.Write($"{id}: red test skipped: {skip}");
                var skipped = p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.RedTest);
                skipped?.Skip(skip);

                // No red tests; an earlier attempt's snapshot (a retry) stays, otherwise an empty one tells the later steps so.
                if (!File.Exists(Path.Combine(run.RunFolder, RedTestSnapshot.FileName)))
                {
                    await new RedTestSnapshot([]).SaveAsync(run.RunFolder, ct).ConfigureAwait(false);
                }

                return null;
            }

            var testPaths = RedTestPlan.TestPaths(p._config);
            await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { RedTestUnfinished = true }, ct).ConfigureAwait(false);
            p.Write($"{id}: red test");
            var prompt = PromptLibrary.RedTestPrompt(run.Item, run.Triage, testPaths, p._config.Commands, run.Context);
            var result = await WriteTestsAsync(run, prompt, testPaths, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The red-test step failed: {result.Error}").ConfigureAwait(false);
            }

            await SnapshotAsync(run, testPaths, ct).ConfigureAwait(false);
            await CheckRedAsync(run, prompt, testPaths, ct).ConfigureAwait(false);
            await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { RedTestUnfinished = false }, ct).ConfigureAwait(false);
            return null;
        }

        // The red-test agent, which may only write inside the test paths.
        private Task<AgentRunResult> WriteTestsAsync(StepRun run, string prompt, IReadOnlyList<string> testPaths, CancellationToken ct) =>
            p.RunAgentAsync(run.Id, AgentRole.RedTest, run.Worktree, prompt, testPaths, ct,
                Runs.AgentRunRoles.RedTest, images: run.Item.Images, postCheck: async () =>
                {
                    var outside = RedTestPlan.OutsideTestPaths(await AutopilotPipeline.ChangedFilesAsync(run.Worktree, ct).ConfigureAwait(false), testPaths);
                    if (outside.Count == 0)
                    {
                        return null;
                    }

                    // The files are put back as they were at the last commit, so the branch holds no production change from this step.
                    await AutopilotPipeline.RevertFilesAsync(run.Worktree, outside, ct).ConfigureAwait(false);
                    return $"The red-test step wrote outside the test paths: {string.Join(", ", outside)}. It may only write tests. Those files were reverted.";
                });

        // Commits what the agent wrote and keeps the red snapshot: the test files this step wrote, as they are now. The green step compares them after the fix.
        private async Task SnapshotAsync(StepRun run, IReadOnlyList<string> testPaths, CancellationToken ct)
        {
            var id = run.Id;
            var message = CommitMessages.FailingTests(p._config.CommitStyle, run.Item);
            var redCommit = await p._git.CommitAllAsync(run.Worktree, message, ct, dropRunOutput: true).ConfigureAwait(false);
            if (redCommit is null)
            {
                p.Write($"{id}: the red-test step wrote no test, going on to the implementer");
            }

            await DiffScopes.RecordAsync(run.RunFolder, DiffScopes.RedTest, redCommit, ct).ConfigureAwait(false);

            var head = await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            var changes = await p._git.GetChangesAsync(run.BaseCommit, head, ct).ConfigureAwait(false);
            var files = changes
                .Where(c => c.Kind != FileChangeKind.Deleted && !c.Binary && GlobMatcher.IsMatch(c.Path, testPaths))
                .Select(c => c.Path)
                .ToList();
            run.RedTests = RedTestSnapshot.Take(run.Worktree, files);
            await run.RedTests.SaveAsync(run.RunFolder, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Test first, step 2: builds and runs the tests on the worktree and requires that at least one new test really fails.
        /// When every test passes, the red-test agent is asked once for a real failing test and the check runs again. A result
        /// that is still not red goes on with a warning; the result and the failing test names are stored on the Red Test step.
        /// </summary>
        private async Task CheckRedAsync(StepRun run, string prompt, IReadOnlyList<string> testPaths, CancellationToken ct)
        {
            var id = run.Id;
            if (run.RedTests is not { Count: > 0 })
            {
                var none = new RedCheckResult(RedKind.NoTests, [], "The red-test step wrote no test file, so there is nothing to check.");
                Record(id, none);
                p.Write($"{id}: warning: red not proven: {none.Message}");
                return;
            }

            var check = await RunCheckAsync(run, ct).ConfigureAwait(false);
            if (check.Kind == RedKind.RedNotProven)
            {
                p.Write($"{id}: red not proven: every test passed. Asking the red-test agent once for a real failing test");
                var before = await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
                var retry = await WriteTestsAsync(run, PromptLibrary.RedTestRetryPrompt(prompt, [.. run.RedTests.Paths.Order(StringComparer.Ordinal)]), testPaths, ct).ConfigureAwait(false);
                if (retry.Succeeded)
                {
                    await SnapshotAsync(run, testPaths, ct).ConfigureAwait(false);
                    check = await RunCheckAsync(run, ct).ConfigureAwait(false);
                }
                else
                {
                    // The retry's edits are dropped, so the tests stay as the first run left them.
                    await p._git.ResetHardAsync(run.Worktree, before, ct).ConfigureAwait(false);
                    check = check with { Message = $"{check.Message} The second request to the red-test agent failed: {retry.Error}" };
                }

                if (!check.Proven && check.Kind == RedKind.RedNotProven)
                {
                    check = check with { Message = $"{check.Message} The red-test agent was asked once more." };
                }
            }

            Record(id, check);
            p.Write(check.Proven
                ? $"{id}: red proven: {check.Message}"
                : $"{id}: warning: red not proven ({check.Outcome}): {check.Message} Going on to the implementer.");
        }

        private async Task<RedCheckResult> RunCheckAsync(StepRun run, CancellationToken ct)
        {
            try
            {
                return await RedCheck.RunAsync(p.TestRunner, run.Worktree, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new RedCheckResult(RedKind.HostCrash, [], $"The build or test command could not run: {ex.Message}");
            }
        }

        private void Record(string id, RedCheckResult check) =>
            p.AgentRunRecorder?.RecordOutcome(id, Runs.AgentRunRoles.RedTest, check.Outcome,
                check.Proven ? string.Join("\n", check.FailingTests) : check.Message);
    }

    /// <summary>
    /// Implementer round 1, or the slices of a slice plan, and the commit. As the fix step of the test-first stage it
    /// works against the red tests: they are fixed, and the run is stored as "fix".
    /// </summary>
    private sealed class CodeStep(AutopilotPipeline p, bool fix = false) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var item = run.Item;
            var triage = run.Triage;
            var writable = p._config.WritablePaths;
            var plan = !fix && triage.Slices is { Count: >= OutputParser.MinSlices } slices ? slices : null;
            if (fix)
            {
                run.RedTests ??= await RedTestSnapshot.LoadAsync(run.RunFolder, ct).ConfigureAwait(false);
                if (run.RedTests is null)
                {
                    return await p.RejectAsync(item, run.Branch, run.RunFolder, ImplementOutcome.Failed, MissingSnapshotMessage("fix")).ConfigureAwait(false);
                }
            }

            if (run.Resumed is { } finished)
            {
                p.Write($"{id}: implementer skipped: the interrupted run had finished and committed this change");
                run.SelfReview = finished.SelfReview;
                run.ReviewRound = finished.ReviewRound;
                return null;
            }

            IReadOnlyList<string>? redTests = fix && run.RedTests is { Count: > 0 } red ? [.. red.Paths.Order(StringComparer.Ordinal)] : null;
            // A plan an earlier round of this task re-planned (split a slice that was too big) wins over triage's.
            var replanned = plan is not null ? await ReplannedSlices.LoadAsync(run.RunFolder, TriageStore.TextHash(item), ct).ConfigureAwait(false) : null;
            if (replanned is not null)
            {
                plan = [.. replanned.Slices];
            }

            var firstSlice = plan is null ? 1 : await p.FirstOpenSliceAsync(id, run.Branch, plan.Count, run.Retry, replanned is not null, ct).ConfigureAwait(false);
            if (plan is not null && firstSlice <= plan.Count)
            {
                // A slice plan: one implementer round, build and tests, and one commit per slice, in order, on this branch.
                var sliced = await p.ImplementSlicesAsync(item, triage, plan, firstSlice, run.Branch, run.BaseCommit, run.Worktree, run.RunFolder, run.Context, run.Retry, ct).ConfigureAwait(false);
                if (sliced.Failure is not null)
                {
                    return sliced.Failure;
                }

                run.SelfReview = sliced.SelfReview;
                run.ReviewRound = sliced.NextReviewRound;
                await p.MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, run.ReviewRound, ct).ConfigureAwait(false);
                return null;
            }

            // Round 1: implement. A retry of a plan whose slices are all done is one round on the whole change.
            p.Write($"{id}: implementer");
            var implement = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.ImplementerPrompt(item, triage, writable, p._config.Commands, context: run.Context, retry: run.Retry, redTests: redTests, blockedPaths: p.BlockedPaths(), fixStep: fix),
                writable, ct, recordAs: fix ? FixStepId : null, round: 1, session: fix ? FixStepId : "implement", images: item.Images).ConfigureAwait(false);
            if (!implement.Succeeded)
            {
                // A usage limit or a lost sign-in ends a run in the middle of its work: the next run goes on from it.
                await p.TrySaveUnfinishedAsync(id, run.Worktree).ConfigureAwait(false);
                await p.KeepTimedOutWorkAsync(implement.Error, run.Branch, run.RunFolder, ct).ConfigureAwait(false);
                return await p.RejectAsync(item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The implementer run failed: {implement.Error}", implement.Kind).ConfigureAwait(false);
            }

            OutputParser.TryParseSelfReview(implement, out var selfReview, out _);
            run.SelfReview = selfReview;
            var commit = await p._git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(p._config, item, 1), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(run.RunFolder, DiffScopes.Implement, commit, ct).ConfigureAwait(false);
            if (commit is null && run.Retry is null && await p._git.CountCommitsAsync(run.BaseCommit, run.Branch, ct).ConfigureAwait(false) == 0)
            {
                return await p.RejectAsync(item, run.Branch, run.RunFolder, ImplementOutcome.Rejected, "The implementer made no changes.").ConfigureAwait(false);
            }

            await p.MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, run.ReviewRound, ct).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// The green test sub-step: after the fix, the harness builds and tests the worktree and compares each red test
    /// file with its red version. It builds and tests only the projects the branch changed (<see cref="AffectedProjects"/>),
    /// or the configured full commands when none is found. A failed build or test gives the implementer one more fix round
    /// with the failure output, then the step runs again (at most <see cref="MaxAttempts"/> attempts); after the second
    /// failure it rejects the change with a greentest.failed finding. A weakened or deleted red test rejects it at once.
    /// The step is stored as "green-test" with its result, time and the number of attempts in the message.
    /// </summary>
    private sealed class GreenTestStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        // The test files of the base commit (matching the project's test paths), red test files left out, as they were at the base.
        private Task<RedTestSnapshot> ExistingTestsAsync(StepRun run, CancellationToken ct) => ExistingTestsAsync(p, run, ct);

        // Also read by the gate, so the default pipeline compares the existing tests too.
        public static async Task<RedTestSnapshot> ExistingTestsAsync(AutopilotPipeline p, StepRun run, CancellationToken ct)
        {
            var testPaths = RedTestPlan.TestPaths(p._config);
            var files = new List<KeyValuePair<string, string>>();
            foreach (var path in await p._git.ListAllFilesAtAsync(run.BaseCommit, ct).ConfigureAwait(false))
            {
                if (!GlobMatcher.IsMatch(path, testPaths))
                {
                    continue;
                }

                try
                {
                    var content = await p._git.ReadFileAtAsync(run.BaseCommit, path, ct).ConfigureAwait(false);
                    if (RedTestSnapshot.IsComparableText(content))
                    {
                        files.Add(new(path, content));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A binary or unreadable file cannot be compared.
                }
            }

            return new RedTestSnapshot(files);
        }

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            run.RedTests ??= await RedTestSnapshot.LoadAsync(run.RunFolder, ct).ConfigureAwait(false);
            p.Write($"{id}: green test (build, tests, and a check that the red tests are unchanged)");
            var step = p.AgentRunRecorder?.Begin(id, GreenTestStepId);
            if (run.RedTests is null)
            {
                // Never skip the comparison silently: without the red snapshot nothing stops a weakened test.
                var message = MissingSnapshotMessage("green-test");
                step?.End(false, message);
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, message).ConfigureAwait(false);
            }

            var findings = new List<GateFinding>();
            var attempt = 1;
            try
            {
                while (true)
                {
                    findings.Clear();
                    var failed = await RunChecksAsync(run, attempt, ct).ConfigureAwait(false);
                    if (failed is not null)
                    {
                        findings.Add(new GateFinding("greentest.failed", $"The {failed.Name} command failed after the fix (output in {failed.File})."));
                    }

                    // A weakened or deleted red test ends the step at once: a second attempt would only be another chance to weaken it.
                    var doubts = run.SelfReview?.Doubts ?? [];
                    var existing = await ExistingTestsAsync(run, ct).ConfigureAwait(false);
                    var guard = new List<GateFinding>(RedTestGuard.Check(run.RedTests, run.Worktree, doubts, existing).Findings);
                    // A changed assertion is not rejected here: the gate holds it for a person when everything else passes (ADR 0203).
                    guard.AddRange(RedTestGuard.CheckExisting(existing, run.Worktree, doubts, run.RedTests).Findings.Where(f => f.RuleId != RedTestGuard.ExistingLoosenedRule));
                    findings.AddRange(guard);
                    if (failed is null || guard.Count > 0 || attempt >= MaxAttempts)
                    {
                        break;
                    }

                    var fixResult = await FixRoundAsync(run, failed, attempt, ct).ConfigureAwait(false);
                    if (fixResult.Failure is not null)
                    {
                        step?.End(false, $"Attempt {attempt} of {MaxAttempts}: the fix round failed: {fixResult.Failure.Message}");
                        return fixResult.Failure;
                    }

                    if (!fixResult.Changed)
                    {
                        // The implementer changed nothing and names a red test file: a retry cannot change that, a person decides (ADR 0246).
                        var fixDoubts = run.SelfReview?.Doubts ?? [];
                        if (run.RedTests.Paths.Any(path => RedTestGuard.IsReported(path, fixDoubts)))
                        {
                            var reason = $"The {failed.Name} command failed after the fix (output in {failed.File}) and the implementer changed nothing. The implementer's reason: {string.Join("; ", fixDoubts)}";
                            step?.End(false, $"Attempt {attempt} of {MaxAttempts}: {reason}");
                            p.Write($"{id}: {reason}");
                            await p.SaveRedCommitAsync(run.RunFolder, await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                            await WriteRejectedAsync(run.RunFolder, run.Item, run.Branch, reason, [new GateFinding("greentest.failed", reason)], null).ConfigureAwait(false);
                            return new ImplementResult(id, ImplementOutcome.Rejected, reason, run.Branch, run.RunFolder) { QuestionReason = reason };
                        }

                        // Nothing was fixed, so another run would fail the same way.
                        break;
                    }

                    attempt++;
                }
            }
            catch (Exception ex)
            {
                step?.End(false, $"Attempt {attempt} of {MaxAttempts}: {ex.Message}");
                throw;
            }

            var attempts = attempt == 1 ? "1 attempt" : $"{attempt} attempts";
            step?.End(findings.Count == 0, findings.Count == 0
                ? $"Passed after {attempts}."
                : $"Failed after {attempts}: {string.Join("; ", findings.Select(f => f.Message))}");
            if (findings.Count == 0)
            {
                return null;
            }

            var decision = new GateDecision(GateOutcome.Rejected, findings);
            await p.SaveRedCommitAsync(run.RunFolder, await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            await WriteRejectedAsync(run.RunFolder, run.Item, run.Branch, $"The green test step rejected the change after {attempts}.", findings, decision).ConfigureAwait(false);
            return new ImplementResult(id, ImplementOutcome.Rejected, RejectedMessage(decision, null), run.Branch, run.RunFolder, decision);
        }

        /// <summary>The most times the build and tests run: the first run and one more after a fix round.</summary>
        public const int MaxAttempts = 2;

        private sealed record Failed(string Name, string File, string Output);

        // Builds and tests the projects the branch changed; with no project found, the configured full commands run as before.
        // The output of a failed command is kept in the run folder (green-test-<name>.txt, the last failure wins).
        private async Task<Failed?> RunChecksAsync(StepRun run, int attempt, CancellationToken ct)
        {
            var id = run.Id;
            var head = await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            var changes = await p._git.GetChangesAsync(run.BaseCommit, head, ct).ConfigureAwait(false);
            var projects = AffectedProjects.Find(run.Worktree, changes.Select(c => c.Path));
            var hasCommands = !string.IsNullOrWhiteSpace(p._config.Commands?.Build) || !string.IsNullOrWhiteSpace(p._config.Commands?.Test);
            if (projects.Count > 0 && hasCommands)
            {
                p.Write($"{id}: green test, attempt {attempt}: only the affected projects: {string.Join(", ", projects)}");
                foreach (var name in new[] { "build", "test" })
                {
                    foreach (var project in projects)
                    {
                        var command = $"dotnet {name} \"{project}\"";
                        // The test command keeps the flaky rerun (D-061): few failed tests run once more alone, per project.
                        var result = await p.RunCheckAsync(id, "green test", name, command, run.Worktree,
                            Path.Combine(run.RunFolder, $"green-test-{name}"), ct, testCommand: command).ConfigureAwait(false);
                        if (!result.Succeeded)
                        {
                            return await KeepAsync(run, name, $"== {command}{Environment.NewLine}{result.Output}", ct).ConfigureAwait(false);
                        }
                    }
                }

                return null;
            }

            if (hasCommands)
            {
                p.Write($"{id}: green test, attempt {attempt}: no affected project found, running the configured commands");
            }

            foreach (var (name, command) in new[] { ("build", p._config.Commands?.Build), ("test", p._config.Commands?.Test) })
            {
                if (string.IsNullOrWhiteSpace(command))
                {
                    continue;
                }

                var result = await p.RunCheckAsync(id, "green test", name, command.Trim(), run.Worktree, Path.Combine(run.RunFolder, $"green-test-{name}"), ct).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return await KeepAsync(run, name, result.Output, ct).ConfigureAwait(false);
                }
            }

            return null;
        }

        private static async Task<Failed> KeepAsync(StepRun run, string name, string output, CancellationToken ct)
        {
            var file = $"green-test-{name}.txt";
            await File.WriteAllTextAsync(Path.Combine(run.RunFolder, file), output, ct).ConfigureAwait(false);
            return new Failed(name, file, output);
        }

        private sealed record FixRound(bool Changed, ImplementResult? Failure = null);

        // The one more fix round: the implementer gets the failing output and the red tests stay fixed; the change is committed.
        private async Task<FixRound> FixRoundAsync(StepRun run, Failed failed, int attempt, CancellationToken ct)
        {
            var id = run.Id;
            p.Write($"{id}: green test failed on the {failed.Name} command (attempt {attempt} of {MaxAttempts}); the implementer gets one more fix round");
            var writable = p._config.WritablePaths;
            IReadOnlyList<string>? redTests = run.RedTests is { Count: > 0 } red ? [.. red.Paths.Order(StringComparer.Ordinal)] : null;
            var round = run.ReviewRound + 1;
            var fixRun = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, p._config.Commands, context: run.Context, redTests: redTests,
                    blockedPaths: p.BlockedPaths(), checkFailure: new PromptLibrary.CheckFailure(failed.Name, TailOf(failed.Output))),
                writable, ct, round: round, images: run.Item.Images).ConfigureAwait(false);
            if (!fixRun.Succeeded)
            {
                // A usage limit or a lost sign-in says nothing about the change: the work is kept and the run ends as failed.
                await p.TrySaveUnfinishedAsync(id, run.Worktree).ConfigureAwait(false);
                return new FixRound(false, await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The implementer run failed: {fixRun.Error}", fixRun.Kind).ConfigureAwait(false));
            }

            if (OutputParser.TryParseSelfReview(fixRun, out var selfReview, out _))
            {
                run.SelfReview = selfReview;
            }

            var commit = await p._git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(p._config, run.Item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
            if (commit is null)
            {
                p.Write($"{id}: the fix round changed nothing");
                return new FixRound(false);
            }

            run.ReviewRound = round;
            await p.MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, run.ReviewRound, ct).ConfigureAwait(false);
            return new FixRound(true);
        }
    }

    /// <summary>
    /// The reviewer, up to <c>rounds</c> times: when it asks for changes and a round is left, one more implementer
    /// round (the fixes) follows and the change is reviewed again. <c>reviewerDepth</c> goes to the reviewer's prompt.
    /// <para>
    /// With a <c>round</c> parameter the review is split over several steps, one per round (the "full" pipeline, ADR 0152).
    /// A round before the last reviews once; when the reviewer asks for changes, one fix round follows and the next round's
    /// step reads it. The last round (<c>round</c> = <c>rounds</c>) works like the unsplit step: review, and on a request for
    /// changes one fix round and the review again, so the gate gets a verdict on the final head. A later round whose head the
    /// round before approved, with no change since, is skipped. Every fix round counts against the one cap (<see cref="FixRoundCap"/>).
    /// </para>
    /// </summary>
    private sealed class ReviewStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var rounds = IntParameter(definition, "rounds", 1);
            var round = IntParameter(definition, "round", 0);
            var split = round > 0;
            var lastOfSplit = split && round >= rounds;
            var depth = definition.Parameters.TryGetValue("reviewerDepth", out var d) ? d : "standard";
            run.ReviewerDepth = depth;
            var writable = p._config.WritablePaths;
            var reviewRound = run.ReviewRound;
            // A delta attempt reviews its part again after a stop: what the review read is evidence, and it is not in the checkpoint.
            if (run.Delta is null && run.Resumed?.Review is { } finished)
            {
                p.Write($"{id}: reviewer skipped: the interrupted run had finished the review of this change");
                run.Review = finished;
                return null;
            }

            if (split && round > 1 && !run.ReviewFixUnread && run.Review is { Verdict: ReviewVerdict.Approve })
            {
                // The round before approved this very head: reading it again would only repeat that verdict.
                p.Write($"{id}: review round {round} skipped: round {round - 1} approved this head and nothing changed since");
                if (lastOfSplit)
                {
                    await p.RunSecondOpinionAsync(run, ct).ConfigureAwait(false);
                }

                return null;
            }

            // A round before the last of a split review fixes once and leaves the reading of the fix to the next round.
            var reviews = split ? 2 : rounds;
            var reviewAgain = !split || lastOfSplit;
            run.ReviewFixUnread = false;

            // A rebuilt attempt that reverts the base's later work is a defect found here, not by the reviewer (ADR 0240).
            if (await p.GuardAgainstRevertsAsync(run, ct).ConfigureAwait(false) is { } defectStop)
            {
                return defectStop;
            }

            // The reviewer reads the whole change once, after the last slice.
            var review = await p.ReviewAsync(run.Item, run.Triage, run.BaseCommit, run.Branch, run.Worktree, run.Context, reviewRound, ct, depth, run.Delta, run.RunFolder).ConfigureAwait(false);
            await RecordRoundAsync(p, run, reviewRound, review, ct).ConfigureAwait(false);
            if (await p.BlockedPathStopAsync(run, review, ct).ConfigureAwait(false) is { } blockedStop)
            {
                return blockedStop;
            }

            for (var done = 1; done < reviews && review is { Verdict: ReviewVerdict.RequestChanges }; done++)
            {
                if (!await p.TryTakeFixRoundAsync(run, ct).ConfigureAwait(false))
                {
                    break;
                }

                p.Write($"{id}: reviewer asked for changes, implementer round {reviewRound + 1}");
                var fix = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                    PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, p._config.Commands, review.Findings, run.Context, blockedPaths: p.BlockedPaths()), writable, ct, round: reviewRound + 1, images: run.Item.Images).ConfigureAwait(false);
                if (!fix.Succeeded)
                {
                    if (Evals.InfrastructureErrors.ClassifyRun(fix) is null)
                    {
                        break;
                    }

                    // The agent could not run, so this says nothing about the change: it is not gated half fixed.
                    await p.TrySaveUnfinishedAsync(id, run.Worktree).ConfigureAwait(false);
                    return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The implementer run failed: {fix.Error}", fix.Kind).ConfigureAwait(false);
                }

                if (OutputParser.TryParseSelfReview(fix, out var secondSelfReview, out _))
                {
                    run.SelfReview = secondSelfReview;
                }

                var reviewFix = await p._git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(p._config, run.Item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
                await DiffScopes.RecordAsync(run.RunFolder, DiffScopes.SelfReview, reviewFix, ct).ConfigureAwait(false);
                if (reviewFix is null)
                {
                    // The head is the one the reviewer already read, so its finding is still open: reading it again, the
                    // gate and another round would only repeat that. A person decides (ADR 0052).
                    p.Write($"{id}: the fix round changed nothing");
                    run.Review = review;
                    var rerun = await p.RerunUnchangedFixAsync(run, review.Findings, reviewRound + 1, ct).ConfigureAwait(false);
                    if (rerun.Stop is not null)
                    {
                        return rerun.Stop;
                    }

                    secondSelfReview = rerun.SelfReview ?? secondSelfReview;
                }

                reviewRound++;
                await p.MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, reviewRound, ct).ConfigureAwait(false);
                if (!reviewAgain)
                {
                    // The next review round reads this fix.
                    run.ReviewFixUnread = true;
                    break;
                }

                if (await p.GuardAgainstRevertsAsync(run, ct, allowFix: false).ConfigureAwait(false) is { } defectAgain)
                {
                    return defectAgain;
                }

                var asked = review.Findings;
                review = await p.ReviewAsync(run.Item, run.Triage, run.BaseCommit, run.Branch, run.Worktree, run.Context, reviewRound, ct, depth, run.Delta, run.RunFolder).ConfigureAwait(false);
                await RecordRoundAsync(p, run, reviewRound, review, ct).ConfigureAwait(false);
                if (await p.BlockedPathStopAsync(run, review, ct).ConfigureAwait(false) is { } blockedAgain)
                {
                    return blockedAgain;
                }

                if (review is { Verdict: ReviewVerdict.RequestChanges } && secondSelfReview is { SaysNotFixed: true })
                {
                    // The implementer said it could not fix the finding and the reviewer still asks for changes.
                    run.Review = review;
                    return await p.FindingStandsAsync(run, review.Findings.Count > 0 ? review.Findings : asked, secondSelfReview.NotFixed, ct).ConfigureAwait(false);
                }
            }

            run.Review = review;
            run.ReviewerFailed = review is null;
            if (split)
            {
                // The next round, and a fix round at the gate, number their rounds after this one.
                run.ReviewRound = reviewRound;
            }

            // A verdict on a head that has changed since is not kept: an interrupted run would skip the review that reads the fix.
            if (review is not null && !run.ReviewFixUnread)
            {
                await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { Review = review, SelfReview = run.SelfReview }, ct).ConfigureAwait(false);
            }

            // Advice only: it runs after the review, changes neither the verdict nor the files, and its failure never fails the run.
            // A split review asks for it once, after its last round.
            if (!split || lastOfSplit)
            {
                await p.RunSecondOpinionAsync(run, ct).ConfigureAwait(false);
            }

            return null;
        }
    }

    /// <summary>
    /// Appends the finished review round to review-rounds.json and stores its verdict and the number of blocking findings on the
    /// reviewer step (#495), so the Pipeline panel can name each round. A history that cannot be written is logged and never fails the run.
    /// </summary>
    private static async Task RecordRoundAsync(AutopilotPipeline p, StepRun run, int round, ReviewResult? review, CancellationToken ct)
    {
        if (review is null)
        {
            return;
        }

        p.AgentRunRecorder?.RecordOutcome(run.Id, Runs.AgentRunRoles.Reviewer,
            review.Verdict == ReviewVerdict.Approve ? Runs.ReviewerOutcomes.Approved : Runs.ReviewerOutcomes.ChangesAsked,
            Runs.ReviewerOutcomes.Details(review.Findings.Count));

        try
        {
            await Autopilot.Core.Review.ReviewRoundHistory.AppendAsync(run.RunFolder, round, review, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Catches up with the base branch, runs the gate on clean checkouts and rejects the change when it fails. A gate that
    /// fails only because the reviewer asked for changes, or because the build or the tests failed, does not end the attempt:
    /// the implementer gets one fix round on the same branch (<see cref="GateFix.MaxRounds"/>) with the blocking findings or
    /// the failing output, then the gate runs again (the reviewer first, when it was the reviewer who failed it). After that
    /// round the gate decides as it always did. Size, paths and risk failures still end the attempt at once. An acceptance
    /// test that is failed or not covered gets the same round, even after a passed gate, because publishing would refuse it (D-097).
    /// </summary>
    private sealed class GateStep(AutopilotPipeline p) : IPipelineStep
    {
        /// <summary>The run folder file the gate appends its start, commands and ends to as it goes (task 919).</summary>
        public const string GateProgressFile = "gate-progress.txt";

        /// <summary>The gate finding for a change to a built-in needs-person path (ADR 0252); the pipeline holds it for a person instead of rejecting.</summary>
        public const string NeedsPersonRule = "paths.needs-person";

        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var branch = run.Branch;

            // The base branch (in a pool, the integration branch) may have moved while the agents worked. Its new head is
            // merged in now, so the gate checks the very files that will be merged and nothing is left to build after it.
            var beforeCatchUp = await p._git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            var baseCommit = run.BaseCommit = await p.CatchUpAsync(run.Item, run.Triage, branch, run.BaseCommit, run.Worktree, run.Context, ct).ConfigureAwait(false);

            // Another task may have taken the number of an ADR this task added: code gives the task's record the next free one (ADR 0053).
            await p.RepairAdrNumbersAsync(id, run.Worktree, beforeCatchUp, baseCommit, ct).ConfigureAwait(false);

            // The gate collects its own facts on clean checkouts.
            p.ReportStage(id, Pool.PoolStages.Approve);
            p.Write($"{id}: merge gate (build and tests on clean checkouts)");
            var gateStep = p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Approve);
            var rounds = 0;
            // Fix rounds after a gate that built and tested, and after one that did not (ADR 0052): each kind gets
            // GateFix.MaxRounds, and all of them count against the run's one cap (FixRoundCap).
            var testedRounds = 0;
            var knownRounds = 0;
            GateFix? fixedBy = null;
            GateInput input;
            GateDecision decision;
            string headCommit;
            Evidence evidence;
            // The changed assertions of existing tests, when approving them is all that is left (ADR 0203).
            IReadOnlyList<AssertionChange>? held = null;
            // Advice only (task 806): the draft targets the base branch of this run, which may not be the branch of the
            // task's own release. The release is the task's, never the one selected in the UI.
            var releases = new Config.ReleaseCatalog(p._config.Releases);
            var targetWarning = releases.TargetWarning(releases.ReleaseOf(run.Item.Labels, run.Item.Iteration), p._config.BaseBranch);
            GateFinding? needsPerson = null;
            while (true)
            {
                held = null;
                needsPerson = null;
                var regenerateFailures = await p.RegenerateAsync(run, ct).ConfigureAwait(false);
                await p.RetrySecondOpinionAsync(run, ct).ConfigureAwait(false);
                headCommit = await p._git.GetCommitAsync(branch, ct).ConfigureAwait(false);
                // The base branch may have been merged in just now: the finished change is on this head.
                var head = headCommit;
                await RunCheckpoint.UpdateAsync(run.RunFolder, c => c.ImplementedHead is null ? c : c with { ImplementedHead = head }, ct).ConfigureAwait(false);
                var acceptanceTests = run.Triage.AcceptanceTests is { Count: > 0 } given ? given : Autopilot.Core.Tasks.AcceptanceTestsSection.Parse(run.Item.Body).Items;
                IReadOnlyList<AtResult>? atResults = null;
                var atDiff = string.Empty;
                if (acceptanceTests.Count > 0)
                {
                    // The reviewer's status wins; a passed or failed whose test is in neither the diff nor the repo becomes not-covered.
                    atDiff = await p._git.GetDiffAsync(baseCommit, branch, ct).ConfigureAwait(false);
                    atResults = Autopilot.Core.Tasks.AtVerifier.Resolve(acceptanceTests, run.SelfReview, run.Review, atDiff, Autopilot.Core.Tasks.AtVerifier.RepoLookup(run.Worktree));
                }

                // A Paths: line a person wrote in the task text is an explicit scope and wins over triage's taskPaths (ADR 0061).
                var gateTriage = Autopilot.Core.Gate.TaskScope.WithDeclaredPaths(run.Triage, run.Item.Body);
                evidence = new Evidence(id, gateTriage, run.SelfReview, run.Review, atResults, run.SecondOpinion) { SecondOpinionNotRun = run.SecondOpinionNotRun, Delta = run.Delta?.Evidence, Labels = run.Item.Labels, TargetWarning = targetWarning, ProofRequested = run.Item.ProofRequested, RegenerateFailures = regenerateFailures };
                Facts.GateCheckLog.Reset(run.RunFolder);
                try
                {
                    // The reviewer's verdict is evidence the gate already has. When it alone rejects the change, the build
                    // and the tests (40 to 60 minutes on a large suite) cannot change the answer and are not run (ADR 0052).
                    var notRun = MergeGate.ReviewFinding(run.Review) is null
                        ? null
                        : KnownRejection.Input(await p._git.GetChangesAsync(baseCommit, headCommit, ct).ConfigureAwait(false), evidence, headCommit);
                    if (notRun is not null && KnownRejection.Decide(notRun, p._config, p.Options.EvaluateGate) is { } known)
                    {
                        p.Write($"{id}: merge gate: {KnownRejection.NotBuilt}");
                        input = notRun;
                        decision = known;
                        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), input.Tests.Log, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // The run folder shows what the gate does while it runs, and the slot shows the command and its minutes (task 919).
                        var progressFile = Path.Combine(run.RunFolder, GateProgressFile);
                        var progress = new Facts.GateProgress(line => File.AppendAllText(progressFile, line + Environment.NewLine), note => p.ReportGateStep(id, note),
                            reportCheck: (check, ok) => Facts.GateCheckLog.Add(run.RunFolder, check, ok),
                            reportCheckStart: check => Facts.GateCheckLog.Start(run.RunFolder, check));
                        progress.Note($"gate started on {headCommit[..Math.Min(12, headCommit.Length)]}");
                        try
                        {
                            using (Facts.GateProgress.Begin(progress))
                            {
                                input = await p.Options.Facts.CollectAsync(id, baseCommit, headCommit, evidence, ct).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            p.ReportGateStep(id, null);
                        }

                        progress.Note("gate commands ended");
                        // The gate's own report names the tests that ran: an acceptance test cited by its Jest title is covered by it.
                        if (atResults is not null && atResults.Any(r => r.Status == AtStatus.NotCovered) && input.Tests.ReportedTestsAfter is { Count: > 0 } ran)
                        {
                            var again = Autopilot.Core.Tasks.AtVerifier.Resolve(acceptanceTests, run.SelfReview, run.Review, atDiff, Autopilot.Core.Tasks.AtVerifier.RepoLookup(run.Worktree), ran);
                            if (again is not null && !again.SequenceEqual(atResults))
                            {
                                atResults = again;
                                evidence = evidence with { AcceptanceTestResults = again };
                                input = input with { Evidence = evidence };
                            }
                        }

                        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), input.Tests.Log, ct).ConfigureAwait(false);
                        p.RecordGateWait(id, input.Tests);
                        if (input.Tests.BuildSucceeded && input.Tests.TestCountsKnown && !input.Tests.TestsCutOff)
                        {
                            p.Options.OnBaseRed?.Invoke(input.Tests.BaseRed, id);
                        }

                        if (input.Tests.FlakyTests.Count > 0)
                        {
                            p.Options.OnFlaky?.Invoke(input.Tests.FlakyTests, id);
                        }

                        if (input.Tests.TestsCutOff && (await RunCheckpoint.LoadAsync(run.RunFolder, ct).ConfigureAwait(false))?.GateCutOffs is 0)
                        {
                            // The first cut-off test run of this run judged nothing: the gate stops like on a timeout and runs
                            // again on the same commit. A second one is a finding (MergeGate), so this cannot go on for ever.
                            await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { GateCutOffs = c.GateCutOffs + 1 }, ct).ConfigureAwait(false);
                            throw Facts.GateTimedOutException.CutOff(input.Tests.Log);
                        }

                        decision = p.Options.EvaluateGate(input, p._config);
                        if (decision.Warnings.Count > 0)
                        {
                            var warningLines = string.Concat(decision.Warnings.Select(w => $"{Environment.NewLine}gate warning [{w.RuleId}] {w.Message}"));
                            await File.AppendAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), warningLines + Environment.NewLine, ct).ConfigureAwait(false);
                        }
                    }

                    // ADR 0252 and the needs-person hold: a change to a needs-person path is never a failure to fix. The finding
                    // is taken out of the decision, so a fix round, the retry note and REJECTED.md name only the other findings.
                    // When it was the only one (build and tests passed, the reviewer approved: a missing approval is its own finding),
                    // the gate passes and the change is published as a draft that a person reviews; auto-merge refuses it.
                    needsPerson = decision.Findings.FirstOrDefault(f => f.RuleId == NeedsPersonRule);
                    if (needsPerson is not null)
                    {
                        var rest = decision.Findings.Where(f => f.RuleId != NeedsPersonRule).ToList();
                        decision = new GateDecision(rest.Count == 0 ? GateOutcome.Passed : decision.Outcome, rest)
                        {
                            Warnings = decision.Warnings,
                            Limits = decision.Limits,
                        };
                    }

                    foreach (var ignored in decision.Warnings.Where(w => w.RuleId == MergeGate.OverrideRule))
                    {
                        p.Write($"{id}: {ignored.Message}");
                    }

                    // A weakened, skipped or deleted assertion in an existing test rejects the change in every pipeline, not only the
                    // full one. An edit the implementer did not name in its doubts only warns: ADR 0092 tells agents to extend existing
                    // test files. Inside the try, so a read error ends the gate step.
                    var existingTests = await GreenTestStep.ExistingTestsAsync(p, run, ct).ConfigureAwait(false);
                    var existingCheck = RedTestGuard.CheckExisting(existingTests, run.Worktree, run.SelfReview?.Doubts ?? [], run.RedTests);
                    var guard = existingCheck.Findings;
                    var weakened = guard.Where(f => f.RuleId != RedTestGuard.ExistingUnreportedRule).ToList();
                    var unreported = guard.Where(f => f.RuleId == RedTestGuard.ExistingUnreportedRule).ToList();
                    // Changed assertions the task text or a person approved are dropped; the rest is held for a person when nothing else rejects (ADR 0203).
                    held = RedTestGuard.ApplyApprovals(weakened, existingCheck, id, run.Item.Body, p.Options.AssertionApprovals, decision.Outcome == GateOutcome.Passed && decision.Findings.Count == 0);

                    if (weakened.Count > 0 || unreported.Count > 0)
                    {
                        decision = new GateDecision(weakened.Count > 0 ? GateOutcome.Rejected : decision.Outcome, [.. decision.Findings, .. weakened])
                        {
                            Warnings = [.. decision.Warnings, .. unreported],
                            Limits = decision.Limits,
                        };
                    }
                }
                catch (Exception ex)
                {
                    if (ex is Facts.GateTimedOutException timedOut)
                    {
                        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), timedOut.Log, CancellationToken.None).ConfigureAwait(false);
                    }

                    gateStep?.End(false, ex.Message);
                    throw;
                }

                if (Gate.Detectors.SecurityDetectorGate.IsOn(definition.Parameters))
                {
                    decision = await SecurityDetectorsAsync(run, decision, baseCommit, headCommit, ct).ConfigureAwait(false);
                }

                RecordGateChecks(run.RunFolder, input, decision, Gate.Detectors.SecurityDetectorGate.IsOn(definition.Parameters));

                // A build and tests that passed on a clean checkout make this head the one a new attempt starts from.
                if (input.Tests.BuildSucceeded && input.Tests.TestsSucceeded)
                {
                    await p.SaveGreenCommitAsync(run.RunFolder, headCommit, ct).ConfigureAwait(false);
                }

                // An acceptance test that is failed or not covered would stop publishing after a passed gate and send the
                // task to a whole new attempt (task 768): it is fixed in this round on the same branch instead (D-097).
                var untested = input.Tests.NotRun is not null;
                var fix = (untested ? knownRounds : testedRounds) < GateFix.MaxRounds ? GateFix.Classify(decision, run.Review, GateFix.GapsOf(Autopilot.Core.Tasks.AcceptanceRemoval.WithoutProposed(atResults, run.Triage))) : null;
                if (fix is null || !await p.TryTakeFixRoundAsync(run, ct).ConfigureAwait(false))
                {
                    break;
                }

                _ = untested ? ++knownRounds : ++testedRounds;
                var fixResult = await FixRoundAsync(run, fix, input, ++rounds, ct).ConfigureAwait(false);
                if (fixResult.Failure is not null)
                {
                    gateStep?.End(false, fixResult.Failure.PersonReason ?? "The fix round failed: " + fixResult.Failure.Message);
                    return fixResult.Failure;
                }

                if (!fixResult.Changed)
                {
                    // Nothing was committed, so the gate would say the same thing about the code. The round's answers still
                    // count: the acceptance results are resolved again from the new self-review.
                    if (atResults is not null)
                    {
                        var again = Autopilot.Core.Tasks.AtVerifier.Resolve(acceptanceTests, run.SelfReview, run.Review, atDiff, Autopilot.Core.Tasks.AtVerifier.RepoLookup(run.Worktree), input.Tests.ReportedTestsAfter);
                        if (again is not null && !again.SequenceEqual(atResults))
                        {
                            atResults = again;
                            evidence = evidence with { AcceptanceTestResults = again };
                            // The decision stays as it was: the gate does not read the acceptance results, and it
                            // already carries the security detectors' warnings.
                            input = input with { Evidence = evidence };
                        }
                    }

                    break;
                }

                fixedBy = fix;
                p.ReportStage(id, Pool.PoolStages.Approve);
                p.Write($"{id}: merge gate again after the fix round (build and tests on clean checkouts)");
            }

            if (targetWarning is not null)
            {
                // Appended once, after the last round: each round writes the gate log anew.
                p.Write($"{id}: merge gate warning: {targetWarning}");
                await File.AppendAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), $"{Environment.NewLine}gate warning: {targetWarning}{Environment.NewLine}", ct).ConfigureAwait(false);
            }

            if (needsPerson is not null && decision.Outcome == GateOutcome.Passed)
            {
                // Shown in the gate report of the pull request; not an error and not a retry.
                p.Write($"{id}: merge gate: held as a draft for a person ({needsPerson.Message})");
                await File.AppendAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), $"{Environment.NewLine}gate hold: {needsPerson.Message} A person reviews this change; it is not auto-merged.{Environment.NewLine}", ct).ConfigureAwait(false);
                decision = new GateDecision(GateOutcome.Passed, decision.Findings)
                {
                    Warnings = [.. decision.Warnings, needsPerson with { Message = needsPerson.Message + " A person reviews this change; it is not auto-merged." }],
                    Limits = decision.Limits,
                };
            }

            gateStep?.End(decision.Outcome == GateOutcome.Passed,
                decision.Outcome == GateOutcome.Passed ? null : string.Join("; ", decision.Findings.Select(f => f.Message)));
            if (rounds > 0 && fixedBy is not null)
            {
                // The pipeline page reads this: one attempt with a fix round, not a red step and a new attempt.
                p.AgentRunRecorder?.RecordOutcome(id, Runs.AgentRunRoles.Approve,
                    decision.Outcome == GateOutcome.Passed ? fixedBy.Outcome : "rejected-after-fix", $"{rounds} round{(rounds == 1 ? string.Empty : "s")}");
            }

            var report = GateReport.Create(input, decision, p._config);
            var diff = await p._git.GetDiffAsync(baseCommit, headCommit, ct).ConfigureAwait(false);
            run.HeadCommit = headCommit;
            run.Evidence = evidence;
            run.Decision = decision;
            run.Report = report;
            run.Diff = diff;

            if (decision.Outcome != GateOutcome.Passed)
            {
                await p.SaveRedCommitAsync(run.RunFolder, headCommit, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "change.patch"), diff, ct).ConfigureAwait(false);
                await report.WriteAsync(run.RunFolder, ct).ConfigureAwait(false);
                // Held for a person (ADR 0203): the changed assertions are all that rejects the change.
                var holdReason = held is { Count: > 0 } && decision.Findings.All(f => f.RuleId == RedTestGuard.ExistingLoosenedRule) ? AssertionApprovals.HoldReason(held) : null;
                if (holdReason is not null)
                {
                    p.Options.AssertionApprovals?.Hold(id, headCommit, held!, DateTimeOffset.UtcNow);
                    p.Write($"{id}: merge gate: held for a person, who approves the changed assertions");
                }

                await WriteRejectedAsync(run.RunFolder, run.Item, branch, holdReason is null ? "The merge gate rejected the change." : "The merge gate holds the change: a person approves its changed assertions.", decision.Findings, decision, report, run.Review?.Findings, run.Review?.Dropped, targetWarning).ConfigureAwait(false);
                return new ImplementResult(id, ImplementOutcome.Rejected, holdReason ?? RejectedMessage(decision, run.Review?.Findings, run.Review?.Dropped), branch, run.RunFolder, decision) { HeadCommit = headCommit, AssertionChangeReason = holdReason };
            }

            await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { GatedHead = headCommit }, ct).ConfigureAwait(false);
            await SaveGatedAsync(run, headCommit, ct).ConfigureAwait(false);
            return null;
        }

        // The result of every check as the pipeline page lists them (#488, ADR 0158), in its order, a failed one with its rules.
        // Builds and Tests pass are written only when the gate built or the diff alone broke a rule of theirs.
        private static void RecordGateChecks(string runFolder, GateInput input, GateDecision decision, bool security)
        {
            string[] Failed(Func<string, bool> rule) => [.. decision.Findings.Select(f => f.RuleId).Where(rule)];
            void Record(string check, string[] rules, bool passed = true)
            {
                // Builds and Tests pass were reported live by the commands; the others start and end in the same breath.
                if (check is not (Facts.GateCheckLog.Builds or Facts.GateCheckLog.Tests))
                {
                    Facts.GateCheckLog.Start(runFolder, check);
                }

                Facts.GateCheckLog.Add(runFolder, check, passed && rules.Length == 0, rules);
            }
            var built = input.Tests.NotRun is null;
            var build = Failed(r => r == "tests.build");
            if (built)
            {
                Record(Facts.GateCheckLog.Builds, build, input.Tests.BuildSucceeded);
            }

            var tests = Failed(r => r.StartsWith("tests.", StringComparison.Ordinal) && r != "tests.build");
            if (built && input.Tests.BuildSucceeded)
            {
                Record(Facts.GateCheckLog.Tests, tests, input.Tests.TestsSucceeded);
            }
            else if (tests.Length > 0)
            {
                Record(Facts.GateCheckLog.Tests, tests);
            }

            if (decision.Findings.FirstOrDefault(f => f.RuleId == "tests.pass") is { } testsFinding)
            {
                Facts.GateCheckLog.AddDetail(runFolder, Facts.GateCheckLog.Tests, testsFinding.Message);
            }

            Record(Facts.GateCheckLog.Scope, Failed(r => r.StartsWith("scope.", StringComparison.Ordinal) || r.StartsWith("paths.", StringComparison.Ordinal)));
            if (security)
            {
                Record(Facts.GateCheckLog.Security, Failed(r => r.StartsWith(Gate.Detectors.SecurityDetectorGate.RulePrefix, StringComparison.Ordinal)));
            }

            Record(Facts.GateCheckLog.Evidence, Failed(r => r.StartsWith("evidence.", StringComparison.Ordinal)));
        }

        // The gate check "security-detectors" (ADR 0152): the built-in detectors read the lines the change adds. What they
        // find is in the run log and the gate log; a secret outside the test paths rejects the change for a person.
        private async Task<GateDecision> SecurityDetectorsAsync(StepRun run, GateDecision decision, string baseCommit, string headCommit, CancellationToken ct)
        {
            var diff = await p._git.GetDiffAsync(baseCommit, headCommit, ct).ConfigureAwait(false);
            var checkedDecision = Gate.Detectors.SecurityDetectorGate.Apply(decision, diff, p._config.Gate.TestPaths);
            var added = checkedDecision.Findings.Skip(decision.Findings.Count).Concat(checkedDecision.Warnings.Skip(decision.Warnings.Count)).ToList();
            var summary = added.Count == 0
                ? "security detectors: nothing found"
                : "security detectors:" + string.Concat(added.Select(f => $"{Environment.NewLine}  [{f.RuleId}] {f.Message}"));
            p.Write($"{run.Id}: {summary}");
            await File.AppendAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), Environment.NewLine + summary + Environment.NewLine, ct).ConfigureAwait(false);
            return checkedDecision;
        }

        // ADR 0056: the passed gate is kept as gated.json, with the review rounds it stands on, so a small change after
        // it (a conflict at the merge, a small edit of the text) can go on top of this head. Without an approval, no record.
        private static async Task SaveGatedAsync(StepRun run, string head, CancellationToken ct)
        {
            if (run.Review is not { Verdict: ReviewVerdict.Approve } review)
            {
                GatedRecord.Delete(run.RunFolder);
                return;
            }

            IReadOnlyList<ApprovedRound> approved = run.Delta switch
            {
                { Read: { FullReview: false, Files.Count: 0 } } delta => delta.Record.Approved,
                { Read: { FullReview: false } read } delta => [.. delta.Record.Approved, new ApprovedRound(head, run.ReviewRound, review, delta.Record.GatedHead, read.Files)],
                _ => [new ApprovedRound(head, run.ReviewRound, review)],
            };
            await new GatedRecord(TriageStore.TextHash(run.Item), head)
            {
                Title = run.Item.Title,
                Body = run.Item.Body ?? string.Empty,
                SelfReview = run.SelfReview,
                ReviewRound = run.ReviewRound,
                Approved = approved,
            }.SaveAsync(run.RunFolder, ct).ConfigureAwait(false);
        }

        // Changed: the fix round committed a change, so the gate runs again. Failure: the agent could not run.
        private sealed record FixRound(bool Changed, ImplementResult? Failure = null);

        // One implementer round on the same branch with the blocking review findings, the acceptance gaps and/or the failing
        // output, then (when the reviewer had asked for changes or an acceptance test was not covered) the reviewer again. Only the failed part of the gate is repeated; the facts are
        // collected again by the caller because the head moved.
        private async Task<FixRound> FixRoundAsync(StepRun run, GateFix fix, GateInput input, int round, CancellationToken ct)
        {
            var id = run.Id;
            var what = string.Join(" and ", new[]
            {
                fix.Review ? "the reviewer's findings" : null,
                fix.FailedCheck is { } c ? $"the failed {c}" : null,
                fix.HasAcceptanceGaps ? "acceptance tests that are not covered" : null,
            }.Where(w => w is not null));
            p.Write($"{id}: the gate found {what}; the implementer gets one fix round on the same branch (round {round})");
            // The reviewer's findings and the acceptance gaps go to the implementer as one list of points to fix.
            IReadOnlyList<string>? findings = fix.Review || fix.HasAcceptanceGaps
                ? [.. fix.Review ? run.Review!.Findings : [], .. fix.AcceptanceGaps ?? []]
                : null;
            var failure = fix.FailedCheck is { } name
                ? new PromptLibrary.CheckFailure(name, fix.BuildFailed ? TailOf(GateFix.HeadOutput(input.Tests)) : GateFix.TestFailureOutput(input.Tests, TailOf(GateFix.HeadOutput(input.Tests))))
                : null;
            if (failure is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(run.RunFolder, $"gate-fix-{round}-{failure.Name}.txt"), input.Tests.Log, ct).ConfigureAwait(false);
            }

            var writable = p._config.WritablePaths;
            var reviewRound = run.ReviewRound + 1;
            var fixRun = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, p._config.Commands, findings, run.Context,
                    blockedPaths: p.BlockedPaths(), checkFailure: failure), writable, ct, round: reviewRound, images: run.Item.Images).ConfigureAwait(false);
            if (!fixRun.Succeeded)
            {
                if (Evals.InfrastructureErrors.ClassifyRun(fixRun) is null)
                {
                    // The agent ran and failed: the change stays as it was, and the gate decides on it now.
                    return new FixRound(false);
                }

                // The agent could not run, so this says nothing about the change: it is not gated half fixed.
                await p.TrySaveUnfinishedAsync(id, run.Worktree).ConfigureAwait(false);
                return new FixRound(false, await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The implementer run failed: {fixRun.Error}", fixRun.Kind).ConfigureAwait(false));
            }

            if (OutputParser.TryParseSelfReview(fixRun, out var selfReview, out _))
            {
                run.SelfReview = selfReview;
            }

            var commit = await p._git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(p._config, run.Item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(run.RunFolder, DiffScopes.SelfReview, commit, ct).ConfigureAwait(false);
            if (commit is null)
            {
                p.Write($"{id}: the fix round changed nothing");
                if (!fix.Review)
                {
                    return new FixRound(false);
                }

                // The reviewer's finding is still open on the very head it was made for: one rerun with it first, else a person (ADR 0239, 0052).
                var rerun = await p.RerunUnchangedFixAsync(run, run.Review!.Findings, reviewRound, ct).ConfigureAwait(false);
                if (rerun.Stop is not null)
                {
                    return new FixRound(false, rerun.Stop);
                }

                selfReview = rerun.SelfReview ?? selfReview;
            }

            run.ReviewRound = reviewRound;
            await p.MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, run.ReviewRound, ct).ConfigureAwait(false);
            if (!fix.Review && !fix.HasAcceptanceGaps && selfReview is { SaysNotFixed: true })
            {
                // No reviewer reads this round, and the implementer says the failing check is still open: the gate would
                // build and test for the same answer, so it decides now on the facts it has (ADR 0052).
                p.Write($"{id}: the implementer says it did not fix the failed {fix.FailedCheck}: {string.Join("; ", selfReview.NotFixed!)}; the gate does not run again");
                return new FixRound(false);
            }

            // The reviewer reads the change again after its own findings, and after acceptance gaps: its status of each
            // acceptance test wins, so without a new review the old "not covered" would stay.
            if (fix.Review || fix.HasAcceptanceGaps)
            {
                if (await p.GuardAgainstRevertsAsync(run, ct, allowFix: false).ConfigureAwait(false) is { } defectFix)
                {
                    return new FixRound(false, defectFix);
                }

                var review = await p.ReviewAsync(run.Item, run.Triage, run.BaseCommit, run.Branch, run.Worktree, run.Context, run.ReviewRound, ct, run.ReviewerDepth, run.Delta, run.RunFolder).ConfigureAwait(false);
                run.Review = review;
                run.ReviewerFailed = review is null;
                await RecordRoundAsync(p, run, run.ReviewRound, review, ct).ConfigureAwait(false);
                if (await p.BlockedPathStopAsync(run, review, ct).ConfigureAwait(false) is { } blockedFix)
                {
                    return new FixRound(false, blockedFix);
                }

                if (review is not null)
                {
                    await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { Review = review, SelfReview = run.SelfReview }, ct).ConfigureAwait(false);
                }

                if (fix.Review && review is { Verdict: ReviewVerdict.RequestChanges } && selfReview is { SaysNotFixed: true })
                {
                    // The implementer said it could not fix the finding and the reviewer still asks for changes: a person decides.
                    return new FixRound(false, await p.FindingStandsAsync(run, review.Findings, selfReview.NotFixed, ct).ConfigureAwait(false));
                }
            }

            return new FixRound(true);
        }
    }

    /// <summary>
    /// Publishes the draft pull request of a change the gate passed. As draft-pr it is the last step and always returns a
    /// result. As pool-branch (<paramref name="handOff"/>, ADR 0152) it publishes the same way and keeps the result for the
    /// recheck step; only a failure ends the run here. The pool merges the published branch into its integration branch.
    /// </summary>
    private sealed class PublishStep(AutopilotPipeline p, bool handOff = false) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var decision = run.Decision!;
            if (await p.Options.WorkItems.GetAsync(id, ct).ConfigureAwait(false) is not { } current || current.Finished
                || string.Equals(current.State, "closed", StringComparison.OrdinalIgnoreCase))
            {
                // Task 1091: closed while it ran, so its work is not published.
                p.Write($"{id}: closed while running, not publishing");
                return new ImplementResult(id, ImplementOutcome.Failed, "The task was closed while it ran, so nothing is published.", run.Branch, run.RunFolder, decision);
            }

            await p.EnsureAdrNumbersFreeAsync(run, ct).ConfigureAwait(false);
            p.Write($"{id}: gate passed, publishing");
            var wording = await ReviewGuideWordingAsync(run, decision, ct).ConfigureAwait(false);
            var publishStep = p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.DraftPr);
            PublishResult published;
            try
            {
                published = await p.Options.Publisher.PublishAsync(new PublishRequest(run.Item, run.Branch, run.Diff, decision, run.Evidence!, run.Report!, NamingTemplates.PullRequestTitleOverride(p._config, run.Item), wording, p._config.RiskPaths, p._config.Gate.TestPaths), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                publishStep?.End(false, ex.Message);
                throw;
            }

            publishStep?.End(published.Succeeded, published.Error);
            if (!published.Succeeded)
            {
                return new ImplementResult(id, ImplementOutcome.Failed, $"The gate passed but publishing failed: {published.Error}", run.Branch, run.RunFolder, decision);
            }

            var result = new ImplementResult(id, ImplementOutcome.Published, "The gate passed. A draft is waiting for a person.", published.BranchName ?? run.Branch, published.Location, decision) { HeadCommit = run.HeadCommit };
            if (!handOff)
            {
                return result;
            }

            run.Published = result;
            return null;
        }

        /// <summary>
        /// The optional model wording of the review guide. The model gets only the facts code selected and returns prose; the files
        /// stay as code chose them. Skipped (off), failed or empty: null, and the guide uses the wording made by code. Never fails the publish.
        /// </summary>
        private async Task<string?> ReviewGuideWordingAsync(StepRun run, Gate.GateDecision decision, CancellationToken ct)
        {
            var id = run.Id;
            if (!p._config.ReviewGuide.Enabled)
            {
                return null;
            }

            try
            {
                var prompt = Local.ReviewGuide.FactsPrompt(run.Diff, decision, run.Evidence, p._config.RiskPaths, p._config.Gate.TestPaths);
                var result = await p.RunAgentAsync(id, AgentRole.ReviewGuide, run.Worktree, prompt, [], ct, Runs.AgentRunRoles.ReviewGuide).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    p.Write($"{id}: review guide wording failed, using the code wording: {result.Error}");
                    return null;
                }

                string? raw = null;
                if (result.StructuredOutput is { ValueKind: System.Text.Json.JsonValueKind.Object } json
                    && json.TryGetProperty("wording", out var w) && w.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    raw = w.GetString();
                }

                var wording = Local.ReviewGuide.CleanWording(raw);
                if (wording is null)
                {
                    p.Write($"{id}: review guide wording was empty, using the code wording");
                }

                return wording;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                p.Write($"{id}: review guide wording failed, using the code wording: {ex.Message}");
                return null;
            }
        }
    }
}
