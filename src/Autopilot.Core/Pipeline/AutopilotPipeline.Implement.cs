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
using Autopilot.Core.Pool;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// The review points of a rework instruction: its bullet lines (each comment prefixed with file:line), or the whole text
    /// as one point when it has none. They reach the implementer like the findings of REJECTED.md.
    /// </summary>
    public static IReadOnlyList<string> ReworkFindings(string instruction)
    {
        var bullets = instruction.ReplaceLineEndings("\n").Split('\n')
            .Where(l => l.StartsWith("- ", StringComparison.Ordinal) && l.Length > 2)
            .Select(l => l[2..])
            .ToList();
        return bullets.Count > 0 ? bullets : [instruction.Trim()];
    }

    /// <summary>
    /// ADR 0251: makes the local branch of a published pull request the remote branch's head when the remote is ahead (or the
    /// local branch is gone). A local branch with commits the remote does not have stays as it is. A failed fetch changes nothing.
    /// </summary>
    private async Task UpdateLocalBranchFromRemoteAsync(string branch, CancellationToken ct)
    {
        var remote = _config.Remote;
        var tracking = $"refs/remotes/{remote}/{branch}";
        var fetch = await GitClient.RunAsync(_git.RepositoryPath, ["fetch", "--quiet", remote, $"+refs/heads/{branch}:{tracking}"], ct).ConfigureAwait(false);
        if (!fetch.Succeeded || await _git.TryGetCommitAsync(tracking, ct).ConfigureAwait(false) is not { } remoteHead)
        {
            return;
        }

        var local = await _git.TryGetCommitAsync($"refs/heads/{branch}", ct).ConfigureAwait(false);
        if (local is null || (local != remoteHead && await _git.IsAncestorAsync(local, remoteHead, ct).ConfigureAwait(false)))
        {
            await GitClient.RunAsync(_git.RepositoryPath, ["update-ref", $"refs/heads/{branch}", remoteHead], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs the pipeline for one item. With <paramref name="reworkInstruction"/> it continues on the task's existing branch
    /// (no 'branch already exists' failure, no clean start) and the instruction is what the implementer must fix.
    /// </summary>
    public Task<ImplementResult> ImplementAsync(string workItemId, CancellationToken ct) => ImplementAsync(workItemId, ct, null);

    // The comments a person wrote since the last implementer run (ADR 0268). A failing read never stops the run.
    public bool HasPersonNotes(WorkItem item) => WithPersonNotes(item).PersonNotes is { Count: > 0 };

    private WorkItem WithPersonNotes(WorkItem item)
    {
        try
        {
            return options.PersonNotes?.Invoke(item.Id) is { Count: > 0 } notes ? item with { PersonNotes = notes } : item;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return item;
        }
    }

    public async Task<ImplementResult> ImplementAsync(string workItemId, CancellationToken ct, string? reworkInstruction)
    {
        if (!ProjectPaths.IsValidId(workItemId))
        {
            return new ImplementResult(workItemId, ImplementOutcome.Failed, ProjectPaths.InvalidIdMessage(workItemId));
        }

        var item = await options.WorkItems.GetAsync(workItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return new ImplementResult(workItemId, ImplementOutcome.NotFound, $"Work item {workItemId} was not found.");
        }

        if (!ProjectPaths.IsValidId(item.Id))
        {
            return new ImplementResult(item.Id, ImplementOutcome.Failed, ProjectPaths.InvalidIdMessage(item.Id));
        }

        if (await HoldUnansweredSecurityAsync(item, ct).ConfigureAwait(false) is { } unanswered)
        {
            return new ImplementResult(item.Id, ImplementOutcome.NotReady, unanswered);
        }

        // A task whose investigation derived an agent-ready change gets that brief added to the text it implements (ADR 0133).
        item = InvestigationStore.WithBrief(item, await InvestigationStore.LoadAsync(_projectRoot, item.Id, options.DataFolder, ct).ConfigureAwait(false));
        var id = item.Id;
        WarnCutComments(item);
        item = await WithTrackerImagesAsync(item, id, ct).ConfigureAwait(false);
        item = WithPersonNotes(item);

        // The steps of the project's chosen pipeline; only that definition is checked.
        List<(IPipelineStep Step, PipelineStep Definition)> steps;
        try
        {
            steps = LoadSteps(options.ResolvePipeline(_config));
        }
        catch (Exception ex) when (ex is PipelineDefinitionException or ArgumentException)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, ex.Message);
        }

        var run = new StepRun(item);

        // Steps that need no worktree (the triage check) run first, in the order of the definition.
        var before = steps.TakeWhile(s => !s.Step.NeedsWorktree).ToList();
        foreach (var (step, definition) in before)
        {
            if (await ClaimLostAsync(run, ct).ConfigureAwait(false) is { } unclaimed)
            {
                return unclaimed;
            }

            if (await step.RunAsync(run, definition, ct).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }

        var repoRoot = await _git.GetRepositoryRootAsync(ct).ConfigureAwait(false);
        if (!SamePath(repoRoot, _projectRoot))
        {
            return new ImplementResult(id, ImplementOutcome.Failed, $"The project folder must be the git repository root ({repoRoot}).");
        }

        var branch = await NamingTemplates.ExistingTaskBranchAsync(_config, id, _git.BranchExistsAsync, ct).ConfigureAwait(false);
        // ADR 0251: a task sent back for red CI works in the branch of its pull request, with the failures as the instruction.
        var ciRework = string.IsNullOrWhiteSpace(reworkInstruction) ? CiRework.Read(ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder)) : null;
        if (ciRework is not null)
        {
            branch = ciRework.Branch;
            reworkInstruction = ciRework.Instruction;
            await UpdateLocalBranchFromRemoteAsync(branch, ct).ConfigureAwait(false);
        }

        var rework = !string.IsNullOrWhiteSpace(reworkInstruction);
        var branchExists = await _git.BranchExistsAsync(branch, ct).ConfigureAwait(false);
        if (rework && !branchExists)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, $"A rework needs the existing branch {branch}, and it does not exist.", branch);
        }

        // A head the gate held for changed assertions and a person approved goes back to the gate as it is: its branch is not renamed.
        RunCheckpoint? approvedHold = !rework && branchExists && _config.Pool.Retry.Continue
            ? await ApprovedHoldOnBranchAsync(id, item, branch, ct).ConfigureAwait(false)
            : null;

        if (!rework && approvedHold is null && branchExists && await KeepRejectedBranchAsync(id, branch, options.WorktreeRoot, options.DataFolder, ct).ConfigureAwait(false))
        {
            branchExists = false;
        }

        if (!rework && branchExists && approvedHold is null)
        {
            return new ImplementResult(id, ImplementOutcome.Failed,
                $"Branch {branch} already exists from an earlier run. Review it, then delete it with 'git branch -D {branch}' to try again.", branch);
        }

        var baseCommit = await ResolveBaseAsync(_config.BaseBranch, ct).ConfigureAwait(false);
        if (baseCommit is null)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, BaseMissingMessage(_config.BaseBranch));
        }

        var context = await LoadContextAsync(baseCommit, ct).ConfigureAwait(false);
        if (context.Missing.Count > 0)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, ContextMissingMessage(context));
        }

        var runFolder = ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder);
        Directory.CreateDirectory(runFolder);
        // How far an earlier run that did not finish got. It counts only for the same task text, and only when a retry continues.
        var textHash = TriageStore.TextHash(item);
        var stored = await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false);
        var saved = _config.Pool.Retry.Continue ? stored : null;
        if (saved?.TextHash != textHash)
        {
            saved = null;
        }

        // A checkpoint kept for a gate hold counts only once a person approved the held changes; else the task starts over as before.
        if (saved?.AssertionHold is not null && !RunCheckpoint.HoldApproved(options.AssertionApprovals, id))
        {
            saved = null;
        }

        // A new run holds its own changes: what an earlier run held can no longer be approved.
        options.AssertionApprovals?.Clear(id);

        // ADR 0086: the pool master rewrote the task as a simpler one with a fresh budget, and the text differs from the one
        // the last attempt worked on (or no checkpoint is left): the new attempt starts from the base branch.
        var freshStart = FreshStart.IsMarked(runFolder) && stored?.TextHash != textHash;
        if (!freshStart)
        {
            FreshStart.Clear(runFolder);
        }

        // The text the kept attempt was made for (ADR 0060); unknown for runs from before it.
        var attemptTextHash = ReadAttemptTextHash(runFolder);
        var previousFindings = ReadPreviousFindings(Path.Combine(runFolder, "REJECTED.md"));
        if (previousFindings.Count == 0 && saved is not null)
        {
            previousFindings = [.. saved.Findings];
        }

        await File.WriteAllTextAsync(Path.Combine(runFolder, BaseFileName), $"{_config.BaseBranch} {baseCommit}", ct).ConfigureAwait(false);

        // ADR 0056: a head that passed the gate and now gets a small new part (a merge conflict, a small edit of the text).
        var delta = rework ? null : await DeltaOfAsync(run, branch, runFolder, textHash, ct).ConfigureAwait(false);
        if (delta is { Reason.Kind: DeltaReason.TextEdit })
        {
            previousFindings = [.. previousFindings, PromptLibrary.TextEditedNote(delta.Record.GatedHead)];
        }
        else if (delta is { AtGatedHead: true } && saved is null && previousFindings.Count == 0)
        {
            // Nothing came after the gate: the change on the kept branch is the finished one, so only the merge is new.
            saved = new RunCheckpoint(textHash) { ImplementedHead = delta.Record.GatedHead, SelfReview = delta.Record.SelfReview, ReviewRound = delta.Record.ReviewRound + 1 };
        }

        if (freshStart && delta is null)
        {
            // The findings of the old text's attempts do not belong to the rewritten task.
            previousFindings = [];
        }

        var worktree = Path.Combine(options.WorktreeRoot, id);
        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        CreatedWorktree created;
        if (rework)
        {
            // The earlier checkpoint belongs to the finished run; the comments are the only open points.
            saved = null;
            Write($"{id}: rework: continuing on the existing branch {branch}");
            await _git.AddWorktreeOnBranchAsync(worktree, branch, ct).ConfigureAwait(false);
            previousFindings = [.. ReworkFindings(reworkInstruction!)];
            created = new CreatedWorktree(new PromptLibrary.RetryContinuation(1, previousFindings), null);
            if (ciRework is not null)
            {
                CiRework.Clear(runFolder);
            }
        }
        else if (approvedHold is not null)
        {
            Write($"{id}: " + (approvedHold.AssertionHold is null ? "the gate was cut off" : "the held assertion changes were approved")
                + $": back to the gate on the same head {CommitId.Short((approvedHold.AssertionHold ?? approvedHold.GateStartedHead)!, 12)}, on the existing branch {branch}");
            await _git.AddWorktreeOnBranchAsync(worktree, branch, ct).ConfigureAwait(false);
            created = new CreatedWorktree(null, approvedHold);
        }
        else
        {
            // A delta attempt (ADR 0056) keeps its kept branch: the gated head is on it.
            created = await CreateWorktreeAsync(run, branch, baseCommit, worktree, runFolder, context, previousFindings, saved, ct, delta, freshStart && delta is null, attemptTextHash is not null && attemptTextHash != textHash).ConfigureAwait(false);
            if (created.Failure is null)
            {
                FreshStart.Clear(runFolder);
            }
        }

        if (delta is not null && created.Retry is null)
        {
            // The run did not continue the kept branch (a failed run, or a conflict nobody resolved): without the gated
            // head under it there is no delta. A run that starts clean also loses the gated result.
            if (created.Failure is null)
            {
                Write($"{id}: the attempt could not start on the gated head, so it goes the full way");
                GatedRecord.Delete(runFolder);
            }

            delta = null;
        }

        if (created.Failure is not null)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, created.Failure, branch, runFolder) { BaseRedReason = created.BaseRed ? created.Failure : null };
        }

        DeleteIfExists(Path.Combine(runFolder, "REJECTED.md"));
        DeleteIfExists(Path.Combine(runFolder, "PULL_REQUEST.md"));
        var retry = delta is null ? created.Retry : created.Retry! with { ApprovedHead = CommitId.Short(delta.Record.GatedHead, 12) };
        saved = created.Saved;
        // The count of cut-off gate runs is kept: the run that follows one must not get a second free stop (ADR 0052).
        var checkpoint = new RunCheckpoint(textHash) { Findings = retry?.Findings ?? previousFindings, Session = saved?.Session, SliceReview = saved?.SliceReview, GateCutOffs = saved?.GateCutOffs ?? 0 };
        // A comment a person wrote since the last implementer run makes this a rework: the kept change stays, but the implementer
        // and the reviewer run again and read the comment (ADR 0268).
        var sentBack = item.PersonNotes is { Count: > 0 };
        if (sentBack && approvedHold is null && saved?.ImplementedHead is not null)
        {
            Write($"{id}: sent back with a comment: the finished change is reworked, implementer and reviewer run again");
        }

        if (retry is not null && !sentBack && !created.CheckFailed && !created.FromGreen && saved?.ImplementedHead is { } finished
            && await _git.GetCommitAsync($"{branch}-attempt-{retry.Attempt}", ct).ConfigureAwait(false) == finished)
        {
            // The change on the kept branch is the finished one: the implementer, and a finished review, are not run again.
            checkpoint = checkpoint with
            {
                Session = null,
                ImplementedHead = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false),
                SelfReview = saved.SelfReview,
                ReviewRound = saved.ReviewRound,
                // A resolved conflict changed the code, so the reviewer reads it again.
                Review = created.Resolved ? null : saved.Review,
            };
            run.Resumed = checkpoint;
        }

        if (approvedHold is not null)
        {
            // The finished change and its approved review are the ones the gate gets; no implementer, no reviewer.
            checkpoint = checkpoint with
            {
                ImplementedHead = approvedHold.AssertionHold ?? approvedHold.GateStartedHead,
                GateStartedHead = approvedHold.GateStartedHead,
                GateResumes = approvedHold.GateResumes + (approvedHold.AssertionHold is null ? 1 : 0),
                SelfReview = approvedHold.SelfReview,
                ReviewRound = approvedHold.ReviewRound,
                Review = approvedHold.Review,
            };
            run.Resumed = checkpoint;
        }

        // ADR 0153: only a run that continues an unfinished one reads just the fix. A new attempt, and a delta attempt
        // (which may need the whole change, ADR 0056), start their review over.
        // A rework also starts it over: a review the pool died in left the head it began on, and that head was never judged.
        if (saved is null || delta is not null || sentBack)
        {
            Autopilot.Core.Review.ReviewedHead.Delete(runFolder);
        }

        await checkpoint.SaveAsync(runFolder, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(runFolder, AttemptTextFileName), textHash, ct).ConfigureAwait(false);
        run.Branch = branch;
        // An approved head is on its old branch, which may lack the commits the base got while it was held. The gate compares
        // with a commit the branch contains (the merge base), so tests other tasks added meanwhile are not "removed"; the
        // catch-up step then merges the current head.
        run.BaseCommit = approvedHold is not null
            ? await _git.MergeBaseAsync(baseCommit, branch, ct).ConfigureAwait(false) ?? baseCommit
            : baseCommit;
        await WriteBaseFileAsync(runFolder, branch, run.BaseCommit, ct).ConfigureAwait(false);
        run.Worktree = worktree;
        run.RunFolder = runFolder;
        run.Context = context;
        run.Retry = retry;
        run.Delta = delta;
        if (delta is not null)
        {
            Write($"{id}: delta attempt on the gated head {CommitId.Short(delta.Record.GatedHead, 12)}: {delta.Reason.Sentence}. The earlier approval stays, the reviewer reads only the new part");
        }

        var keepWorktree = false;
        try
        {
            foreach (var (step, definition) in steps.Skip(before.Count))
            {
                if (await ClaimLostAsync(run, ct).ConfigureAwait(false) is { } unclaimed)
                {
                    return unclaimed;
                }

                if (await step.RunAsync(run, definition, ct).ConfigureAwait(false) is { } result)
                {
                    // A rejected change was judged: the next attempt works on the findings. Without a review nothing
                    // judged it, so the finished steps stay finished.
                    if (result is { Outcome: ImplementOutcome.Rejected, AssertionChangeReason: not null, HeadCommit: { } held } && run.Review is { Verdict: ReviewVerdict.Approve })
                    {
                        // Held for a person's approval of changed assertions (ADR 0203): the finished change and its review are
                        // kept, so the run after the approval goes back to the gate on this head. Without the approval they are not used.
                        await RunCheckpoint.UpdateAsync(runFolder, c => c with { AssertionHold = held, ImplementedHead = held, Review = run.Review, SelfReview = run.SelfReview ?? c.SelfReview }, ct).ConfigureAwait(false);
                    }
                    else if ((result.Outcome == ImplementOutcome.Rejected && !run.ReviewerFailed) || result.PublishRefusedReason is not null)
                    {
                        RunCheckpoint.Delete(runFolder);
                        if (result.PublishRefusedReason is not null)
                        {
                            // A refused text (ADR 0325) usually comes from the agent's own summary or review. The checkpoint and the
                            // gated record (which holds the approved review) would bring them back: the next attempt writes them again.
                            GatedRecord.Delete(runFolder);
                        }
                    }

                    return result;
                }
            }

            return new ImplementResult(id, ImplementOutcome.Failed, "The pipeline ended without a result: it has no publish step.", branch, runFolder);
        }
        catch (OperationCanceledException)
        {
            // Stopped from outside (Ctrl+C, a cancelled job): what the agent had not committed is kept.
            keepWorktree = !await TrySaveUnfinishedAsync(id, worktree).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            keepWorktree = !await TrySaveUnfinishedAsync(id, worktree).ConfigureAwait(false);
            await WriteRejectedAsync(runFolder, item, branch, $"The run stopped with an error: {ex.Message}", [], null).ConfigureAwait(false);
            return new ImplementResult(id, ImplementOutcome.Failed, ex.Message, branch, runFolder);
        }
        finally
        {
            // A session the checkpoint dropped or replaced on the way is nobody's to resume (ADR 0287).
            options.Runner.SweepSessions();
            if (!keepWorktree)
            {
                await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            }
        }
    }

    // Commits what the agent had not committed. False when that failed: then the worktree must stay, and the pool's
    // cleanup of leftovers tries again before it removes it.

    /// <summary>
    /// A branch left by this task's own rejected run (its run folder holds REJECTED.md) is kept as <c>-attempt-N</c>, like the
    /// pool does before a retry, so the retry can start. Any other branch is not ours to move. Returns whether it was kept.
    /// </summary>
    private async Task<RunCheckpoint?> ApprovedHoldOnBranchAsync(string id, WorkItem item, string branch, CancellationToken ct)
    {
        // A held head waits for a person's approval; a head whose gate was cut off needs none: its review approved it already.
        if (await RunCheckpoint.LoadAsync(ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder), ct).ConfigureAwait(false)
                is not { Review.Verdict: ReviewVerdict.Approve } stored
            || stored.TextHash != TriageStore.TextHash(item)
            || stored.GatedHead is not null || stored.MergeWaiting is not null
            || (stored.AssertionHold is not null && !RunCheckpoint.HoldApproved(options.AssertionApprovals, id))
            // A cut-off gate: a person's comment since then is unread, so the change is reworked instead of gated again.
            || (stored.AssertionHold is null && item.PersonNotes is { Count: > 0 })
            || (stored.AssertionHold ?? stored.GateStartedHead) is not { } held)
        {
            return null;
        }

        return await _git.GetCommitAsync(branch, ct).ConfigureAwait(false) is { } head
            && string.Equals(head, held, StringComparison.OrdinalIgnoreCase) ? stored : null;
    }

    private async Task<bool> KeepRejectedBranchAsync(string id, string branch, string worktreeRoot, string? dataFolder, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(ProjectPaths.RunFolder(_projectRoot, id, dataFolder), "REJECTED.md")))
        {
            return false;
        }

        await RemoveWorktreeIfPresentAsync(Path.Combine(worktreeRoot, id)).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            var kept = $"{branch}-attempt-{attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (!await _git.BranchExistsAsync(kept, ct).ConfigureAwait(false))
            {
                await _git.KeepBranchAsync(branch, kept, ct).ConfigureAwait(false);
                Write($"{id}: kept the branch {branch} of the rejected run as {kept}");
                return true;
            }
        }
    }
}
