using System.Globalization;
using Autopilot.Core.Config;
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
    public WorkItem Item { get; } = item;
    public string Id => Item.Id;
    public TriageResult Triage { get; set; } = null!;
    public string Branch { get; set; } = string.Empty;
    public string BaseCommit { get; set; } = string.Empty;
    public string Worktree { get; set; } = string.Empty;
    public string RunFolder { get; set; } = string.Empty;
    public ProjectContext Context { get; set; } = ProjectContext.Empty;
    public PromptLibrary.RetryContinuation? Retry { get; set; }
    public SelfReview? SelfReview { get; set; }
    public ReviewResult? Review { get; set; }
    public int ReviewRound { get; set; } = 1;
    public Evidence? Evidence { get; set; }
    public GateDecision? Decision { get; set; }
    public GateReport? Report { get; set; }
    public string Diff { get; set; } = string.Empty;
    public string HeadCommit { get; set; } = string.Empty;

    /// <summary>The red test files as they were after the red-test step. Null when that step left none.</summary>
    public RedTestSnapshot? RedTests { get; set; }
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
        ("implement", p => new ImplementStep(p)),
        (RedTestStepId, p => new RedTestStep(p)),
        (FixStepId, p => new ImplementStep(p, fix: true)),
        (GreenTestStepId, p => new GreenTestStep(p)),
        ("review", p => new ReviewStep(p)),
        (PipelineRegistry.GateStepId, p => new GateStep(p)),
        ("publish", p => new PublishStep(p)),
    ];

    /// <summary>The ids of the fix and green-test sub-steps of the test-first stage; they are also the roles of their stored steps.</summary>
    public const string FixStepId = "fix";

    public const string RedTestStepId = "red-test";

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
                return new ImplementResult(id, ImplementOutcome.NotReady,
                    $"The text of work item {id} changed since it was triaged. Run 'autopilot triage {id}' again.");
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
    /// The red-test step: the agent writes the tests first and commits them. The harness takes the test files the agent
    /// changed (by <c>gate.testPaths</c>), keeps their content as the red snapshot and saves it in the run folder, where
    /// the fix and green-test steps read it. A run with no test file changed is rejected: there is nothing to keep fixed.
    /// </summary>
    private sealed class RedTestStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var writable = p._config.WritablePaths;
            p.Write($"{id}: red test (the agent writes the failing tests)");
            var result = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.RedTestPrompt(run.Item, run.Triage, writable, run.Context), writable, ct, recordAs: RedTestStepId, round: 1).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The red test run failed: {result.Error}").ConfigureAwait(false);
            }

            await p._git.CommitAllAsync(run.Worktree, CommitMessages.Build(p._config.CommitStyle, run.Item, 1), ct).ConfigureAwait(false);
            var head = await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            var changes = await p._git.GetChangesAsync(run.BaseCommit, head, ct).ConfigureAwait(false);
            var testPaths = p._config.Gate?.TestPaths ?? new GateConfig().TestPaths;
            var files = changes
                .Where(c => c.Kind != FileChangeKind.Deleted && !c.Binary && GlobMatcher.IsMatch(c.Path, testPaths))
                .Select(c => c.Path)
                .ToList();
            if (files.Count == 0)
            {
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Rejected, "The red test step wrote no test file (none matches gate.testPaths).").ConfigureAwait(false);
            }

            run.RedTests = RedTestSnapshot.Take(run.Worktree, files);
            await run.RedTests.SaveAsync(run.RunFolder, ct).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// Implementer round 1, or the slices of a slice plan, and the commit. As the fix step of the test-first stage it
    /// works against the red tests: they are fixed, and the run is stored as "fix".
    /// </summary>
    private sealed class ImplementStep(AutopilotPipeline p, bool fix = false) : IPipelineStep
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

            IReadOnlyList<string>? redTests = fix && run.RedTests is { Count: > 0 } red ? [.. red.Paths.Order(StringComparer.Ordinal)] : null;
            var firstSlice = plan is null ? 1 : await p.FirstOpenSliceAsync(id, run.Branch, plan.Count, run.Retry, ct).ConfigureAwait(false);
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
                return null;
            }

            // Round 1: implement. A retry of a plan whose slices are all done is one round on the whole change.
            p.Write($"{id}: implementer");
            var implement = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.ImplementerPrompt(item, triage, writable, p._config.Commands, context: run.Context, retry: run.Retry, redTests: redTests),
                writable, ct, recordAs: fix ? FixStepId : null, round: 1).ConfigureAwait(false);
            if (!implement.Succeeded)
            {
                return await p.RejectAsync(item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The implementer run failed: {implement.Error}").ConfigureAwait(false);
            }

            OutputParser.TryParseSelfReview(implement, out var selfReview, out _);
            run.SelfReview = selfReview;
            var commit = await p._git.CommitAllAsync(run.Worktree, CommitMessages.Build(p._config.CommitStyle, item, 1), ct).ConfigureAwait(false);
            if (commit is null && run.Retry is null)
            {
                return await p.RejectAsync(item, run.Branch, run.RunFolder, ImplementOutcome.Rejected, "The implementer made no changes.").ConfigureAwait(false);
            }

            return null;
        }
    }

    /// <summary>
    /// The green test sub-step: after the fix, the harness builds and tests the worktree and compares each red test
    /// file with its red version. A failed build or test, or a weakened red test, rejects the change. The step is stored
    /// as "green-test" with its result and time.
    /// </summary>
    private sealed class GreenTestStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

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
            try
            {
                foreach (var (name, command) in new[] { ("build", p._config.Commands?.Build), ("test", p._config.Commands?.Test) })
                {
                    if (string.IsNullOrWhiteSpace(command))
                    {
                        continue;
                    }

                    var result = p.Options.RunSliceCommand is { } runCommand
                        ? await runCommand(command.Trim(), run.Worktree, ct).ConfigureAwait(false)
                        : await p.RunShellAsync(command.Trim(), run.Worktree, ct).ConfigureAwait(false);
                    if (!result.Succeeded)
                    {
                        var file = $"green-test-{name}.txt";
                        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, file), result.Output, ct).ConfigureAwait(false);
                        findings.Add(new GateFinding("greentest.failed", $"The {name} command failed after the fix (output in {file})."));
                        break;
                    }
                }

                findings.AddRange(RedTestGuard.Check(run.RedTests, run.Worktree, run.SelfReview?.Doubts ?? []).Findings);
            }
            catch (Exception ex)
            {
                step?.End(false, ex.Message);
                throw;
            }

            step?.End(findings.Count == 0, findings.Count == 0 ? null : string.Join("; ", findings.Select(f => f.Message)));
            if (findings.Count == 0)
            {
                return null;
            }

            var decision = new GateDecision(GateOutcome.Rejected, findings);
            await WriteRejectedAsync(run.RunFolder, run.Item, run.Branch, "The green test step rejected the change.", findings, decision).ConfigureAwait(false);
            return new ImplementResult(id, ImplementOutcome.Rejected, RejectedMessage(decision, null), run.Branch, run.RunFolder, decision);
        }
    }

    /// <summary>
    /// The reviewer, up to <c>rounds</c> times: when it asks for changes and a round is left, one more implementer
    /// round (the fixes) follows and the change is reviewed again. <c>reviewerDepth</c> goes to the reviewer's prompt.
    /// </summary>
    private sealed class ReviewStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var rounds = IntParameter(definition, "rounds", 1);
            var depth = definition.Parameters.TryGetValue("reviewerDepth", out var d) ? d : "standard";
            var writable = p._config.WritablePaths;
            var reviewRound = run.ReviewRound;

            // The reviewer reads the whole change once, after the last slice.
            var review = await p.ReviewAsync(run.Item, run.Triage, run.BaseCommit, run.Branch, run.Worktree, run.Context, reviewRound, ct, depth).ConfigureAwait(false);
            for (var done = 1; done < rounds && review is { Verdict: ReviewVerdict.RequestChanges }; done++)
            {
                p.Write($"{id}: reviewer asked for changes, implementer round {reviewRound + 1}");
                var fix = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                    PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, p._config.Commands, review.Findings, run.Context), writable, ct, round: reviewRound + 1).ConfigureAwait(false);
                if (!fix.Succeeded)
                {
                    break;
                }

                if (OutputParser.TryParseSelfReview(fix, out var secondSelfReview, out _))
                {
                    run.SelfReview = secondSelfReview;
                }

                await p._git.CommitAllAsync(run.Worktree, CommitMessages.Build(p._config.CommitStyle, run.Item, 2), ct).ConfigureAwait(false);
                reviewRound++;
                review = await p.ReviewAsync(run.Item, run.Triage, run.BaseCommit, run.Branch, run.Worktree, run.Context, reviewRound, ct, depth).ConfigureAwait(false);
            }

            run.Review = review;
            return null;
        }
    }

    /// <summary>Catches up with the base branch, runs the gate on clean checkouts and rejects the change when it fails.</summary>
    private sealed class GateStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var branch = run.Branch;

            // The base branch (in a pool, the integration branch) may have moved while the agents worked. Its new head is
            // merged in now, so the gate checks the very files that will be merged and nothing is left to build after it.
            var baseCommit = run.BaseCommit = await p.CatchUpAsync(run.Item, run.Triage, branch, run.BaseCommit, run.Worktree, run.Context, ct).ConfigureAwait(false);

            // The gate collects its own facts on clean checkouts.
            p.ReportStage(id, "gate");
            p.Write($"{id}: merge gate (build and tests on clean checkouts)");
            var gateStep = p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Gate);
            var headCommit = await p._git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            var evidence = new Evidence(id, run.Triage, run.SelfReview, run.Review);
            GateInput input;
            GateDecision decision;
            try
            {
                input = await p.Options.Facts.CollectAsync(id, baseCommit, headCommit, evidence, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "gate-log.txt"), input.Tests.Log, ct).ConfigureAwait(false);
                decision = p.Options.EvaluateGate(input, p._config);
            }
            catch (Exception ex)
            {
                gateStep?.End(false, ex.Message);
                throw;
            }

            gateStep?.End(decision.Outcome == GateOutcome.Passed,
                decision.Outcome == GateOutcome.Passed ? null : string.Join("; ", decision.Findings.Select(f => f.Message)));
            var report = GateReport.Create(input, decision, p._config);
            var diff = await p._git.GetDiffAsync(baseCommit, headCommit, ct).ConfigureAwait(false);
            run.HeadCommit = headCommit;
            run.Evidence = evidence;
            run.Decision = decision;
            run.Report = report;
            run.Diff = diff;

            if (decision.Outcome != GateOutcome.Passed)
            {
                await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "change.patch"), diff, ct).ConfigureAwait(false);
                await report.WriteAsync(run.RunFolder, ct).ConfigureAwait(false);
                await WriteRejectedAsync(run.RunFolder, run.Item, branch, "The merge gate rejected the change.", decision.Findings, decision, report, run.Review?.Findings).ConfigureAwait(false);
                return new ImplementResult(id, ImplementOutcome.Rejected, RejectedMessage(decision, run.Review?.Findings), branch, run.RunFolder, decision);
            }

            return null;
        }
    }

    /// <summary>Publishes the draft pull request of a change the gate passed. The last step: it always returns a result.</summary>
    private sealed class PublishStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var decision = run.Decision!;
            p.Write($"{id}: gate passed, publishing");
            var publishStep = p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Publish);
            PublishResult published;
            try
            {
                published = await p.Options.Publisher.PublishAsync(new PublishRequest(run.Item, run.Branch, run.Diff, decision, run.Evidence!, run.Report!, CommitMessages.PullRequestTitle(p._config.CommitStyle, run.Item)), ct).ConfigureAwait(false);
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

            return new ImplementResult(id, ImplementOutcome.Published, "The gate passed. A draft is waiting for a person.", published.BranchName ?? run.Branch, published.Location, decision);
        }
    }
}
