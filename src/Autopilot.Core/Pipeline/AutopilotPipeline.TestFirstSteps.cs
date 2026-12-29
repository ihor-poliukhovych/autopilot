using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Paths;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Pipeline;

// The test-first steps and the implementer step, split out of AutopilotPipeline.Steps.cs to keep that file under the size limit.
public sealed partial class AutopilotPipeline
{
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
            // The files the step creates are told apart from what was there before it (ADR 0317). A failed step leaves no record.
            var start = await p._git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            var carried = await RedTestFiles.UnchangedAsync(p._git, run.RunFolder, start, ct).ConfigureAwait(false);
            RedTestFiles.Delete(run.RunFolder);
            var prompt = PromptLibrary.RedTestPrompt(run.Item, run.Triage, testPaths, p._config.Commands, run.Context);
            var result = await WriteTestsAsync(run, prompt, testPaths, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The red-test step failed: {result.Error}").ConfigureAwait(false);
            }

            await SnapshotAsync(run, testPaths, start, carried, ct).ConfigureAwait(false);
            await CheckRedAsync(run, prompt, testPaths, start, carried, ct).ConfigureAwait(false);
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
        private async Task SnapshotAsync(StepRun run, IReadOnlyList<string> testPaths, string start, IReadOnlyList<string> carried, CancellationToken ct)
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
            await RedTestFiles.SaveAsync(p._git, run.RunFolder, start, head, carried, testPaths, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Test first, step 2: builds and runs the tests on the worktree and requires that at least one new test really fails.
        /// When every test passes, the red-test agent is asked once for a real failing test and the check runs again. A result
        /// that is still not red goes on with a warning; the result and the failing test names are stored on the Red Test step.
        /// </summary>
        private async Task CheckRedAsync(StepRun run, string prompt, IReadOnlyList<string> testPaths, string start, IReadOnlyList<string> carried, CancellationToken ct)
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
                    await SnapshotAsync(run, testPaths, start, carried, ct).ConfigureAwait(false);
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
                PromptLibrary.ImplementerPrompt(item, triage, writable, p._config.Commands, context: run.Context, retry: run.Retry, redTests: redTests, blockedPaths: p.BlockedPaths(), fixStep: fix, alwaysRunTests: p._config.Gate.AlwaysRunTests),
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
}
