using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Diagnostics;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    private sealed record SlicedRun(ImplementResult? Failure, SelfReview? SelfReview, int NextReviewRound);

    /// <summary>The commit line that marks a slice as done (built and tested) on the task branch.</summary>
    public static string SliceMarker(string id, int number, int count) => $"Autopilot-Slice: {id} {number}/{count}";

    /// <summary>
    /// The first slice that is not done yet. Only a retry that continued from a kept attempt branch can have done
    /// slices: those whose marker commit is on the branch, counted from slice 1 without a gap.
    /// </summary>
    private async Task<int> FirstOpenSliceAsync(string id, string branch, int count, PromptLibrary.RetryContinuation? retry, bool replanned, CancellationToken ct)
    {
        var number = 1;
        // A re-planned plan has another number of slices than the one the first slices were marked with.
        while (retry is not null && number <= count
            && await _git.HasCommitMessageAsync(branch, "^" + (replanned ? Regex.Escape(SliceMarker(id, number, 0))[..^1] + @"\d+" : Regex.Escape(SliceMarker(id, number, count))) + "$", ct).ConfigureAwait(false))
        {
            number++;
        }

        return number;
    }

    /// <summary>
    /// Works a slice plan in order from <paramref name="first"/>: for each slice one implementer round, the build and
    /// the tests in the worktree, and one commit that marks the slice done. A slice that fails stops the run; the done
    /// slices stay committed, so the retry starts at the failed one. With <c>reviewEachSlice</c> every slice but the
    /// last gets a review (and one fix round, kept only when the build and tests still pass); the last slice is
    /// reviewed with the whole change by the caller.
    /// </summary>
    private async Task<SlicedRun> ImplementSlicesAsync(
        WorkItem item, TriageResult triage, IReadOnlyList<TriageSlice> initialPlan, int first, string branch, string baseCommit, string worktree,
        string runFolder, ProjectContext context, PromptLibrary.RetryContinuation? retry, CancellationToken ct)
    {
        var id = item.Id;
        var writable = _config.WritablePaths;
        // A slice that is too big may be split by the implementer (a re-plan): the plan then changes while it is worked.
        var plan = initialPlan;
        var replans = 0;
        string? replanReason = null;
        SelfReview? selfReview = null;
        if (first > 1)
        {
            Write($"{id}: slices 1 to {first - 1} of {plan.Count} are already committed, starting at slice {first}");
        }

        // The review of an earlier slice that a stopped run left open. Without an answer the reviewer reads that slice
        // again now; findings it had given go to the next slice, which must fix them.
        var pending = (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false))?.SliceReview;
        if (pending is { Findings: null } && triage.ReviewEachSlice && pending.Slice == first - 1)
        {
            var again = await ReviewSliceAsync(item, triage, new PromptLibrary.SliceStep(pending.Slice, plan), baseCommit, branch, worktree, runFolder, context, ct).ConfigureAwait(false);
            if (again.Failure is not null)
            {
                return new SlicedRun(again.Failure, null, 0);
            }

            selfReview = again.SelfReview ?? selfReview;
            pending = (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false))?.SliceReview;
        }

        var carried = pending is not null && pending.Slice < first ? pending.Findings : null;
        for (var number = first; number <= plan.Count; number++)
        {
            var step = new PromptLibrary.SliceStep(number, plan) { ReplanReason = replanReason };
            replanReason = null;
            ReportStage(id, Pool.PoolStages.Slice(step.Label));
            Write($"{id}: implementer, {step.Label}");
            var run = await RunAgentAsync(id, AgentRole.Implementer, worktree,
                PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, carried, context, number == first ? retry : null, slice: step, blockedPaths: BlockedPaths(), alwaysRunTests: _config.Gate.AlwaysRunTests),
                writable, ct, round: number, session: $"slice {number}/{plan.Count}", images: item.Images, slice: number).ConfigureAwait(false);
            if (!run.Succeeded)
            {
                await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: false), ct, dropRunOutput: true).ConfigureAwait(false);
                await KeepTimedOutWorkAsync(run.Error, branch, runFolder, ct).ConfigureAwait(false);
                return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Failed, $"the implementer run failed: {run.Error}", carried, run.Kind).ConfigureAwait(false), null, 0);
            }

            if (OutputParser.TryParseSelfReview(run, out var sliceReview, out _))
            {
                selfReview = sliceReview;
            }

            // What the implementer says when it changes nothing: its claim that the goal is met, else its own summary. Advice only.
            var claim = OutputParser.TryParseAlreadyDone(run, out var alreadyDone) ? alreadyDone : null;
            var noChangeReason = NoChangeReason(claim, sliceReview);

            // The slice is too big: instead of failing it, the implementer split it. The plan is replaced from this slice on, the
            // work of this round stays in the worktree for the smaller slice, and the round runs again. Logged on the task.
            if (replans < ReplannedSlices.MaxReplans && OutputParser.TryParseReplan(run, out var replan))
            {
                var (newPlan, problem) = ReplannedSlices.Apply(plan, number, replan);
                if (newPlan is null)
                {
                    Write($"{id}: {step.Label}: the re-plan was refused ({problem}); the slice goes on as it is");
                }
                else
                {
                    replans++;
                    var detail = string.Join("\n", newPlan.Select((s, i) => $"{i + 1}. {s.Title}"));
                    var summary = $"Slice plan re-planned at slice {number}: {step.Label} was too big ({(replan.Reason.Length > 0 ? replan.Reason : "no reason given")}). The plan now has {newPlan.Count} slices.";
                    Write($"{id}: {summary}");
                    await new ReplannedSlices(TriageStore.TextHash(item), newPlan).SaveAsync(runFolder, ct).ConfigureAwait(false);
                    await LogOnTaskAsync(id, summary, detail, ct).ConfigureAwait(false);
                    plan = newPlan;
                    replanReason = replan.Reason.Length > 0 ? replan.Reason : "too big for one round";
                    number--;
                    continue;
                }
            }

            var notes = new List<string>();
            var checks = await RunSliceChecksAsync(id, step, worktree, runFolder, baseCommit, ct, notes).ConfigureAwait(false);
            if (checks is not null)
            {
                // The build or the tests failed although the agent reported the slice done: it gets the failing output and
                // one more round in this slice. The round is an ordinary implementer run, so the role's own limits apply to it.
                Write($"{id}: {step.Label}: {checks.Summary}; the implementer gets the output and one more round");
                var again = await RunAgentAsync(id, AgentRole.Implementer, worktree,
                    PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, carried, context, slice: step, blockedPaths: BlockedPaths(),
                        checkFailure: new PromptLibrary.CheckFailure(checks.Name, TailOf(checks.Output)), alwaysRunTests: _config.Gate.AlwaysRunTests),
                    writable, ct, round: number, images: item.Images, slice: number).ConfigureAwait(false);
                if (!again.Succeeded)
                {
                    await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: false), ct, dropRunOutput: true).ConfigureAwait(false);
                    return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Failed, $"the implementer run failed: {again.Error}", carried, again.Kind).ConfigureAwait(false), null, 0);
                }

                if (OutputParser.TryParseSelfReview(again, out var fixedReview, out _))
                {
                    selfReview = fixedReview;
                }

                checks = await RunSliceChecksAsync(id, step, worktree, runFolder, baseCommit, ct, notes).ConfigureAwait(false);
                if (checks is not null)
                {
                    await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: false), ct, dropRunOutput: true).ConfigureAwait(false);
                    await SaveRedCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Rejected, checks.Summary + " (also after one more round)" + (claim is null ? string.Empty : $"; the implementer had said the slice was already done: {noChangeReason}"), carried).ConfigureAwait(false), null, 0);
                }
            }

            var commit = await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: true), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(runFolder, DiffScopes.Implement, commit, ct).ConfigureAwait(false);
            if (commit is null)
            {
                // Work an earlier attempt left on the branch (a "not finished" commit of this slice) counts when the build and tests above pass (D-069).
                var onBranch = (number == first && retry is not null)
                    || await _git.HasCommitMessageAsync(branch, "^" + Regex.Escape(NamingTemplates.OneLine(step.Label)) + @" \(not finished", ct).ConfigureAwait(false);
                if (!onBranch)
                {
                    // Nothing left to do is not a failure when the implementer says so with evidence that code re-checks, and the
                    // build and tests above passed. Anything else is today's failure, now with the implementer's reason (D-079).
                    var problem = claim is null ? "no claim" : VerifyEvidence(worktree, claim.Evidence);
                    if (claim is null || problem is not null)
                    {
                        var what = claim is null
                            ? "the implementer made no changes"
                            : $"the implementer made no changes and said the slice was already done, but its evidence did not check out ({problem})";
                        return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Rejected, what + (noChangeReason is null ? string.Empty : $"; its reason: {noChangeReason}"), carried).ConfigureAwait(false), null, 0);
                    }

                    await _git.CommitAllOrEmptyAsync(worktree, SliceCommitMessage(item, step, done: true, claim), ct, dropRunOutput: true).ConfigureAwait(false);
                    var found = string.Join(", ", claim.Evidence.Take(MaxEvidenceShown).Select(e => $"{e.File}:{e.Line}"));
                    Write($"{id}: {step.Label} was already done by an earlier slice: no changes ({claim.Reason}; {found})");
                    await LogOnTaskAsync(id, $"Slice {number} of {plan.Count} done without changes: already done by an earlier slice.", $"{claim.Reason}\n{found}", ct).ConfigureAwait(false);
                }
                else
                {
                    // The kept branch already held the whole slice: the marker still has to be on the branch, or the next run does the slice again.
                    await _git.CommitAllOrEmptyAsync(worktree, SliceCommitMessage(item, step, done: true), ct, dropRunOutput: true).ConfigureAwait(false);
                }
            }

            // With no test over a changed project the line does not claim tests (ADR 0108); the slice still passes.
            Write(notes.Count > 0
                ? $"{id}: {step.Label} committed, build passes; {string.Join("; ", notes)}"
                : $"{id}: {step.Label} committed, build and tests pass");
            await SaveGreenCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            // What was carried into this slice is part of it now. Its own review is open until it is worked off.
            carried = null;
            var reviewed = triage.ReviewEachSlice && number < plan.Count;
            await SaveSliceReviewAsync(runFolder, reviewed ? new PendingSliceReview(number) : null, ct).ConfigureAwait(false);
            if (reviewed)
            {
                var done = await ReviewSliceAsync(item, triage, step, baseCommit, branch, worktree, runFolder, context, ct).ConfigureAwait(false);
                if (done.Failure is not null)
                {
                    return new SlicedRun(done.Failure, null, 0);
                }

                selfReview = done.SelfReview ?? selfReview;
            }
        }

        return new SlicedRun(null, selfReview, triage.ReviewEachSlice ? plan.Count : 1);
    }

    private const int MaxEvidenceShown = 5;
    private const int MaxReasonChars = 400;

    /// <summary>Why the implementer changed nothing, for the park reason: its claim, else its summary and doubts. Null when it said nothing.</summary>
    internal static string? NoChangeReason(SliceAlreadyDone? claim, SelfReview? review)
    {
        var text = claim is not null
            ? claim.Reason
            : review is null ? string.Empty : string.Join(" ", new[] { review.Summary }.Concat(review.Doubts));
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length == 0 ? null : text.Length <= MaxReasonChars ? text : text[..MaxReasonChars] + "...";
    }

    /// <summary>
    /// Re-checks the evidence of an "already done" claim against the worktree: every file exists inside it (and is not in .git)
    /// and has the named line. Null when all of it checks out, else what did not.
    /// </summary>
    internal static string? VerifyEvidence(string worktree, IReadOnlyList<AlreadyDoneEvidence> evidence)
    {
        var root = Path.GetFullPath(worktree).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var e in evidence)
        {
            var full = Path.GetFullPath(Path.Combine(root, e.File));
            var relative = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full[root.Length..] : null;
            if (relative is null || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0] == ".git")
            {
                return $"{e.File} is not a file of the repository";
            }

            if (!File.Exists(full))
            {
                return $"{e.File} does not exist";
            }

            if (File.ReadLines(full).Skip(e.Line - 1).FirstOrDefault() is null)
            {
                return $"{e.File} has no line {e.Line}";
            }
        }

        return null;
    }

    // A failing write of the task's history never stops a run.
    private async Task LogOnTaskAsync(string id, string summary, string? detail, CancellationToken ct)
    {
        try
        {
            if (options.LogOnTask is { } log)
            {
                await log(id, summary, detail, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"{id}: the history of the task could not be written: {ex.Message}");
        }
    }

    private static Task SaveSliceReviewAsync(string runFolder, PendingSliceReview? pending, CancellationToken ct) =>
        RunCheckpoint.UpdateAsync(runFolder, c => c with { SliceReview = pending }, ct);

    // SelfReview: of a kept fix round. Failure: the agent could not run, so the run ends with the review still open.
    private sealed record SliceReviewDone(SelfReview? SelfReview = null, ImplementResult? Failure = null);

    // The review of one slice (not the last) and, when it asks for changes, one fix round that is kept only when the
    // build and the tests still pass.
    private async Task<SliceReviewDone> ReviewSliceAsync(
        WorkItem item, TriageResult triage, PromptLibrary.SliceStep step, string baseCommit, string branch, string worktree, string runFolder, ProjectContext context, CancellationToken ct)
    {
        var id = item.Id;
        var review = await ReviewAsync(item, triage, baseCommit, branch, worktree, context, step.Number, ct).ConfigureAwait(false);
        if (review is not { Verdict: ReviewVerdict.RequestChanges })
        {
            // Without an answer the review stays open until the next slice is committed.
            if (review is not null)
            {
                await SaveSliceReviewAsync(runFolder, null, ct).ConfigureAwait(false);
            }

            return new SliceReviewDone();
        }

        await SaveSliceReviewAsync(runFolder, new PendingSliceReview(step.Number, review.Findings), ct).ConfigureAwait(false);
        Write($"{id}: reviewer asked for changes to {step.Label}");
        var head = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
        var writable = _config.WritablePaths;
        var fix = await RunAgentAsync(id, AgentRole.Implementer, worktree,
            PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, review.Findings, context, slice: step, blockedPaths: BlockedPaths(), alwaysRunTests: _config.Gate.AlwaysRunTests), writable, ct, round: step.Number, images: item.Images, slice: step.Number).ConfigureAwait(false);
        if (!fix.Succeeded && Evals.InfrastructureErrors.ClassifyRun(fix) is not null)
        {
            await TrySaveUnfinishedAsync(id, worktree).ConfigureAwait(false);
            return new SliceReviewDone(Failure: await RejectAsync(item, branch, runFolder, ImplementOutcome.Failed, $"The implementer run failed: {fix.Error}", fix.Kind).ConfigureAwait(false));
        }

        if (fix.Succeeded && await RunSliceChecksAsync(id, step, worktree, runFolder, baseCommit, ct).ConfigureAwait(false) is null)
        {
            var sliceFix = await _git.CommitAllAsync(worktree, NamingTemplates.Commit(_config, item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(runFolder, DiffScopes.SelfReview, sliceFix, ct).ConfigureAwait(false);
            await SaveSliceReviewAsync(runFolder, null, ct).ConfigureAwait(false);
            return new SliceReviewDone(OutputParser.TryParseSelfReview(fix, out var fixReview, out _) ? fixReview : null);
        }

        Write($"{id}: the fix of {step.Label} did not pass, it was undone");
        await _git.ResetHardAsync(worktree, head, ct).ConfigureAwait(false);
        await SaveSliceReviewAsync(runFolder, null, ct).ConfigureAwait(false);
        return new SliceReviewDone();
    }

    // What failed after a slice: Summary for the log and the rejection, Name ("build" or "test") and the whole Output for the agent.
    private sealed record SliceCheckFailure(string Summary, string Name, string Output);

    private const int MaxFailureOutputChars = 8000;

    /// <summary>The end of a command's output, where the errors are, cut to what fits a prompt.</summary>
    internal static string TailOf(string output)
    {
        output ??= string.Empty;
        if (output.Length <= MaxFailureOutputChars)
        {
            return output;
        }

        var cut = output[^MaxFailureOutputChars..];
        var newline = cut.IndexOf((char)10);
        return "... (the start of the output is cut)" + Environment.NewLine + (newline >= 0 ? cut[(newline + 1)..] : cut);
    }

    /// <summary>Runs the configured build and test commands in the worktree. Null when both pass, else what failed.</summary>
    private async Task<SliceCheckFailure?> RunSliceChecksAsync(string id, PromptLibrary.SliceStep step, string worktree, string runFolder, string baseCommit, CancellationToken ct, List<string>? notes = null)
    {
        notes?.Clear();
        var plan = await PlanSliceChecksAsync(worktree, baseCommit, ct).ConfigureAwait(false);
        if (plan?.NoTestNote is { } note)
        {
            notes?.Add(note);
        }

        foreach (var (name, command) in new[] { ("build", _config.Commands?.Build), ("test", _config.Commands?.Test) })
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                continue;
            }

            Write($"{id}: {step.Label}: {name} ({command.Trim()})");
            var outputBase = Path.Combine(runFolder, $"slice-{step.Number}-{name}");
            var result = await RunOneAsync().ConfigureAwait(false);
            if (!result.Succeeded && IsNxDatabaseError(result.Output))
            {
                // Nx ran every task and then failed to write its own database: not the change, so run once more, with no fix round.
                Write($"{id}: {step.Label}: {name}: the tasks succeeded and only an Nx database error followed; treated as an infrastructure error, run once more");
                result = await RunOneAsync().ConfigureAwait(false);
            }

            if (!result.Succeeded)
            {
                var file = $"slice-{step.Number}-{name}.txt";
                await File.WriteAllTextAsync(Path.Combine(runFolder, file), result.Output, ct).ConfigureAwait(false);
                var what = Process.CommandLineLimit.Refused(result.Output)
                    ? $"the {name} command did not start: the command line is too long for the shell (output in {file})"
                    : $"the {name} command failed after the slice (output in {file})";
                return new SliceCheckFailure(what, name, result.Output);
            }

            async Task<SliceCommandResult> RunOneAsync()
            {
                var run = name == "test"
                    ? await RunScopedTestAsync(id, step.Label, command.Trim(), worktree, plan, outputBase, ct).ConfigureAwait(false)
                    : await RunCheckAsync(id, step.Label, name, command.Trim(), worktree, outputBase, ct).ConfigureAwait(false);
                if (run.Succeeded && name == "build" && plan is { ExtraBuilds.Count: > 0 })
                {
                    run = await RunExtraBuildsAsync(id, step.Label, command.Trim(), worktree, plan, ct).ConfigureAwait(false);
                }

                return run;
            }
        }

        return null;
    }

    /// <summary>True when the output says "Successfully ran targets" and after it only an Nx "DB transaction error" line (no other error text).</summary>
    internal static bool IsNxDatabaseError(string output)
    {
        const string Ok = "Successfully ran targets";
        var at = output.LastIndexOf(Ok, StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }

        var after = output[(at + Ok.Length)..].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var sawDbError = false;
        foreach (var line in after)
        {
            if (line.Contains("DB transaction error", StringComparison.Ordinal))
            {
                sawDbError = true;
            }
            else if (line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("fail", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return sawDbError;
    }

    // With gate.scope "affected": the plan of the branch's changes against the merge base (ADR 0071), shared by the build and the
    // test step. Null for scope full. The plan also says which changed projects the configured build does not cover and which no test covers (ADR 0108).
    private async Task<TestPlan?> PlanSliceChecksAsync(string worktree, string baseCommit, CancellationToken ct)
    {
        if (_config.Gate?.Scope is not (GateScopes.Affected or GateScopes.Ci))
        {
            return null;
        }

        try
        {
            var changes = await _git.GetWorktreeChangesAsync(worktree, baseCommit, ct).ConfigureAwait(false);
            return new GateFactsCollector(_git, _config, options.WorktreeRoot).PlanForCheck(worktree, changes);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            return TestPlan.FullByFallback($"the changes could not be read: {ex.Message}");
        }
    }

    // Each changed project the configured build does not build is built on its own (ADR 0108).
    private async Task<SliceCommandResult> RunExtraBuildsAsync(string id, string label, string buildCommand, string worktree, TestPlan plan, CancellationToken ct)
    {
        var output = new StringBuilder();
        foreach (var project in plan.ExtraBuilds)
        {
            var command = BuildCoverage.BuildCommandFor(buildCommand, project);
            Write($"{id}: {label}: build ({command}); the configured build does not cover {project}");
            var result = await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
            output.AppendLine($"== {command}").AppendLine(result.Output);
            if (!result.Succeeded)
            {
                return new SliceCommandResult(false, output.ToString());
            }
        }

        return new SliceCommandResult(true, output.ToString());
    }

    // The test step after a slice or a resolved conflict (ADR 0071). With gate.scope "affected" it runs what the gate would for the
    // branch's changes against the merge base: only the picked test projects, or nothing for a docs-only change. A full or fallback
    // plan runs the configured command as before. Each test run keeps the flaky rule of RunCheckAsync.
    private async Task<SliceCommandResult> RunScopedTestAsync(string id, string label, string command, string worktree, TestPlan? plan, string outputBase, CancellationToken ct)
    {
        if (plan is null)
        {
            return await RunCheckAsync(id, label, "test", command, worktree, outputBase, ct).ConfigureAwait(false);
        }

        Write($"{id}: {label}: {plan.Description}");
        if (plan.BuildOnly)
        {
            return new SliceCommandResult(true, plan.Description);
        }

        if (!plan.IsAffected)
        {
            return await RunCheckAsync(id, label, "test", command, worktree, outputBase, ct).ConfigureAwait(false);
        }

        var output = new StringBuilder().AppendLine(plan.Description);
        var index = 0;
        foreach (var project in plan.TestProjects)
        {
            var projectCommand = GateFactsCollector.AffectedTestCommand(command, project, plan.UnfilteredTestProjects.Contains(project, StringComparer.OrdinalIgnoreCase),
                plan.TestFilters.TryGetValue(project, out var classFilter) ? classFilter : null);
            Write($"{id}: {label}: test ({projectCommand})");
            var result = await RunCheckAsync(id, label, "test", command, worktree, outputBase + $"-p{index++}", ct, projectCommand).ConfigureAwait(false);
            output.AppendLine($"== {projectCommand}").AppendLine(result.Output);
            if (!result.Succeeded)
            {
                return new SliceCommandResult(false, output.ToString());
            }
        }

        return new SliceCommandResult(true, output.ToString());
    }

    // One build or test command of the checks after a slice or a fix. The test command gets the gate's rule for flaky
    // tests (D-029): few failed tests are run once more alone. What was flaky is logged and kept in <outputBase>-flaky.txt.
    private async Task<SliceCommandResult> RunCheckAsync(string id, string label, string name, string command, string worktree, string outputBase, CancellationToken ct, string? testCommand = null)
    {
        if (name != "test")
        {
            return await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
        }

        Func<string, CancellationToken, Task<Process.ProcessResult>>? shell = options.RunSliceCommand is null
            ? null
            : async (line, token) =>
            {
                var ran = await RunCommandAsync(line, worktree, token).ConfigureAwait(false);
                return new Process.ProcessResult(ran.Succeeded ? 0 : 1, ran.Output, string.Empty, ran.Output, false, TimeSpan.Zero);
            };
        var tests = await new GateFactsCollector(_git, _config, options.WorktreeRoot).RunTestsAsync(id, label, worktree, shell, ct, testCommand).ConfigureAwait(false);
        if (tests.FlakyTests.Count > 0)
        {
            Write($"{id}: {label}: flaky, passed when run again alone: {string.Join(", ", tests.FlakyTests)}");
            await File.WriteAllTextAsync(outputBase + "-flaky.txt", tests.Output, ct).ConfigureAwait(false);
        }

        return new SliceCommandResult(tests.Succeeded, tests.Output);
    }

    /// <summary>The configured build and test commands, run through <see cref="RunCommandAsync"/>.</summary>
    private sealed class ConfiguredTestRunner(AutopilotPipeline p) : ITestRunner
    {
        public Task<SliceCommandResult?> BuildAsync(string worktree, CancellationToken ct) => RunAsync(p._config.Commands?.Build, worktree, ct);

        public Task<SliceCommandResult?> TestAsync(string worktree, CancellationToken ct) => RunAsync(p._config.Commands?.Test, worktree, ct);

        private async Task<SliceCommandResult?> RunAsync(string? command, string worktree, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(command) ? null : await p.RunCommandAsync(command.Trim(), worktree, ct).ConfigureAwait(false);
    }

    private ITestRunner TestRunner => options.TestRunner ?? new ConfiguredTestRunner(this);

    private Task<SliceCommandResult> RunCommandAsync(string command, string worktree, CancellationToken ct) =>
        options.RunSliceCommand is { } run ? run(command, worktree, ct) : RunShellAsync(command, worktree, ct);

    private async Task<SliceCommandResult> RunShellAsync(string command, string worktree, CancellationToken ct)
    {
        var result = await Process.ShellRunner.RunAsync(command, worktree, _config.Gate.CommandTimeout(), GateFactsCollector.CommandEnvironment, ct, _config.PassEnvironment).ConfigureAwait(false);
        return new SliceCommandResult(result.Succeeded, result.Output);
    }

    private async Task<ImplementResult> RejectSliceAsync(
        WorkItem item, string branch, string runFolder, PromptLibrary.SliceStep step, ImplementOutcome outcome, string what, IReadOnlyList<string>? openReviewFindings, AgentFailureKind? kind = null)
    {
        var kept = step.Number > 1 ? $" Slices 1 to {step.Number - 1} are done and stay committed on {branch}; the retry starts at slice {step.Number}." : string.Empty;
        var reason = $"The slice plan stopped at {step.Label}: {what}.{kept}";
        Write($"{item.Id}: {reason}");
        // A rejection drops the checkpoint, so open review findings travel in the file the next attempt reads.
        await WriteRejectedAsync(runFolder, item, branch, reason, [new GateFinding("slice.failed", $"{step.Label}: {what}")], null, reviewerFindings: openReviewFindings).ConfigureAwait(false);
        return new ImplementResult(item.Id, outcome, reason, branch, runFolder, Kind: kind);
    }

    /// <summary>
    /// The commit of one slice: the first line from the slice title, the task title and the slice label in the body and,
    /// when the slice is done (its build and tests pass), the <see cref="SliceMarker"/> line a retry looks for.
    /// </summary>
    private string SliceCommitMessage(WorkItem item, PromptLibrary.SliceStep step, bool done, SliceAlreadyDone? alreadyDone = null)
    {
        var message = NamingTemplates.SliceCommit(_config, item, step.Plan[step.Number - 1].Title);
        var split = message.IndexOf("\n\n", StringComparison.Ordinal);
        var header = split >= 0 ? message[..split] : message;
        var footer = split >= 0 ? message[(split + 2)..] + "\n" : string.Empty;
        // One line each: a retry searches for the label at the start of a line.
        var label = NamingTemplates.OneLine(step.Label);
        var body = $"Task: {NamingTemplates.OneLine(item.Title)}\n\n{label}{(done ? string.Empty : " (not finished: the run or its build and tests failed)")}";
        if (alreadyDone is not null)
        {
            body += $"\n\nAlready done by an earlier slice, no changes: {string.Join(", ", alreadyDone.Evidence.Take(MaxEvidenceShown).Select(e => $"{e.File}:{e.Line}"))}";
        }

        return $"{header}\n\n{body}\n\n{footer}{(done ? SliceMarker(item.Id, step.Number, step.Plan.Count) : string.Empty)}".TrimEnd();
    }
}
