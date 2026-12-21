namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>Where the assertion changes held for a person and their approvals are kept; null when the pipeline has none.</summary>
    internal Gate.AssertionApprovalStore? ApprovalStore => options.AssertionApprovals;

    /// <summary>
    /// The last step of "full" (ADR 0152): ends the run with the result the pool-branch step published. The check after the
    /// merge is not run here, because the merge happens after the run: the pool merges the published branch into its
    /// integration branch and builds and tests the merge result before it moves the branch (<c>pool.integration.verify</c>);
    /// a failed check undoes the merge, and the post-merge-check.log in the run folder holds its output. The step says so in
    /// the run log and in the result, so nothing claims a check that did not run.
    /// </summary>
    private sealed class RecheckStep(AutopilotPipeline p) : IPipelineStep
    {
        /// <summary>What the result of a run on "full" adds to the published message.</summary>
        public const string Note = "A pool with an integration branch merges it there and builds and tests the merge result before it keeps the merge.";

        public bool NeedsWorktree => false;

        public Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            if (run.Published is not { } published)
            {
                // Only a definition without the pool-branch step before this one gets here.
                return Task.FromResult<ImplementResult?>(new ImplementResult(run.Id, ImplementOutcome.Failed,
                    $"The {RecheckStepId} step has nothing to hand over: the {PoolBranchStepId} step did not run before it.", run.Branch, run.RunFolder));
            }

            // Only a pool run reports its stage. A single-task run has no pool step to show, so it writes no progress line for one.
            if (p.StageReporter is not null)
            {
                p.Write($"{run.Id}: recheck: {Note}");
            }

            return Task.FromResult<ImplementResult?>(published with { Message = $"{published.Message} {Note}" });
        }
    }
}
