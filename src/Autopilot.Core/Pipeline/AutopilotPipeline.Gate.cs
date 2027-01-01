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
    /// <summary>
    /// Merges the current head of the base branch into the task branch when it moved since the task started. When the
    /// merge conflicts, one implementer run resolves the conflicts in place. Returns the base the gate compares with:
    /// the new head when the branch now contains it, otherwise the old base (the merge was undone); and whether an agent
    /// resolved conflicts on the way, which no reviewer has read yet.
    /// </summary>
    private async Task<(string Base, bool ResolvedByAgent)> CatchUpAsync(WorkItem item, TriageResult triage, string branch, string baseCommit, string worktree, ProjectContext context, string runFolder, CancellationToken ct)
    {
        var id = item.Id;
        var current = (await _git.ResolveBaseAsync(_config.BaseBranch, _config.Remote, ct).ConfigureAwait(false))?.Branch.Commit;
        if (current is null || current == baseCommit)
        {
            return (baseCommit, false);
        }

        if (await _git.IsAncestorAsync(current, branch, ct).ConfigureAwait(false))
        {
            return (current, false);
        }

        var before = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
        var message = CommitMessages.MergeBase(_config.BaseBranch, branch);
        Write($"{id}: {_config.BaseBranch} moved since the task started, merging its head before the gate");
        var (head, conflicts) = await _git.StartMergeAsync(worktree, current, message, ct).ConfigureAwait(false);
        if (head is not null)
        {
            if (await Autopilot.Core.Review.ReviewedHead.ReadAsync(runFolder, ct).ConfigureAwait(false) == before)
            {
                // git merged it alone: nothing of the task is new here, so a later round does not read other tasks' work as its fix.
                await Autopilot.Core.Review.ReviewedHead.WriteAsync(runFolder, head, ct).ConfigureAwait(false);
            }

            return (current, false);
        }

        var resolve = await ResolveConflictsAsync(item, triage, worktree, conflicts, context, ct).ConfigureAwait(false);
        if (resolve.Succeeded && conflicts.Count > 0 && !HasConflictMarkers(worktree, conflicts))
        {
            // Also when the agent kept only this task's version, which changes no file: the merge is recorded, and the reviewer reads what it drops.
            // An agent that committed the merge itself leaves nothing to record.
            _ = await GitClient.MergeInProgressAsync(worktree, ct).ConfigureAwait(false)
                ? await _git.CommitAllOrEmptyAsync(worktree, message, ct, dropRunOutput: true).ConfigureAwait(false)
                : await _git.CommitAllAsync(worktree, message, ct, dropRunOutput: true).ConfigureAwait(false);
            if (await _git.IsAncestorAsync(current, branch, ct).ConfigureAwait(false))
            {
                return (current, true);
            }
        }

        // Not resolved: the branch stays on the old base, and the merge into the base branch shows the conflict later.
        await _git.AbortMergeAsync(worktree, ct).ConfigureAwait(false);
        // The agent may have changed files the merge did not touch. They are dropped with the merge, so nothing unread stays in the worktree.
        await _git.DiscardChangesAsync(worktree, branch, before, ct).ConfigureAwait(false);
        Write($"{id}: the conflicts were not resolved, the merge was undone");
        return (baseCommit, false);
    }

    /// <summary>
    /// Stores the commit the System diff compares the task branch with: the newest commit of the base the branch contains,
    /// so the work other tasks merged meanwhile is not shown as this task's change.
    /// </summary>
    private async Task WriteBaseFileAsync(string runFolder, string branch, string baseCommit, CancellationToken ct)
    {
        var contained = await _git.MergeBaseAsync(baseCommit, branch, ct).ConfigureAwait(false) ?? baseCommit;
        await File.WriteAllTextAsync(Path.Combine(runFolder, BaseFileName), $"{_config.BaseBranch} {contained}", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// After the base branch was merged into the task branch: when a record the task added in <c>adr.path</c> has a
    /// number that a record of the base branch also has, the task's record gets the next free number, in code and
    /// in its own commit (ADR 0053). A failure is written to the log and the run goes on; the gate then shows the clash.
    /// </summary>
    private async Task RepairAdrNumbersAsync(string id, string worktree, string taskRevision, string baseCommit, CancellationToken ct)
    {
        try
        {
            foreach (var moved in await AdrNumberRepair.RunAsync(_git, worktree, _config.Adr.Path, taskRevision, baseCommit, ct).ConfigureAwait(false))
            {
                Write($"{id}: {_config.BaseBranch} already has an ADR numbered {moved.OldNumber}; this task's record is now {moved.To}");
            }
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            Write($"{id}: the ADR numbers could not be repaired after the merge: {ex.Message}");
        }
    }

    /// <summary>
    /// The gate's findings and, when the reviewer asked for changes, what it asked for: the pool master reads this
    /// message to classify the failure and write the notes for the next attempt (D-037).
    /// </summary>
    public static string RejectedMessage(GateDecision decision, IReadOnlyList<string>? reviewFindings, IReadOnlyList<DroppedFinding>? droppedFindings = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var text = new StringBuilder($"The merge gate rejected the change ({decision.Findings.Count} finding(s)):");
        foreach (var finding in decision.Findings)
        {
            text.Append($"\n- [{finding.RuleId}] {finding.Message}");
        }

        if (reviewFindings is { Count: > 0 } && decision.Findings.Any(f => f.RuleId == "evidence.review"))
        {
            text.Append("\nThe reviewer asked for:");
            foreach (var finding in reviewFindings)
            {
                text.Append($"\n- {finding}");
            }
        }

        // The reviewer said request-changes but code dropped all its findings (no evidence, style, a guess): the gate still rejects,
        // and the dropped findings show why, so the rejection can be understood.
        if (droppedFindings is { Count: > 0 } && decision.Findings.Any(f => f.RuleId == "evidence.review"))
        {
            text.Append("\nThe reviewer's findings that code dropped:");
            foreach (var dropped in droppedFindings)
            {
                text.Append($"\n- {dropped.Finding} (dropped: {dropped.Reason})");
            }
        }

        return text.ToString();
    }

    private static bool HasConflictMarkers(string worktree, IReadOnlyList<string> files) =>
        files.Any(file =>
        {
            var path = Path.Combine(worktree, file);
            return File.Exists(path) && File.ReadLines(path).Any(line =>
                line.StartsWith("<<<<<<< ", StringComparison.Ordinal) || line.StartsWith(">>>>>>> ", StringComparison.Ordinal) || line == "=======");
        });

    private async Task<ImplementResult> RejectAsync(WorkItem item, string branch, string runFolder, ImplementOutcome outcome, string reason, AgentFailureKind? kind = null)
    {
        await WriteRejectedAsync(runFolder, item, branch, reason, [], null).ConfigureAwait(false);
        return new ImplementResult(item.Id, outcome, reason, branch, runFolder, Kind: kind);
    }

    private static async Task WriteRejectedAsync(
        string runFolder, WorkItem item, string branch, string reason, IReadOnlyList<GateFinding> findings, GateDecision? decision, GateReport? report = null, IReadOnlyList<string>? reviewerFindings = null,
        IReadOnlyList<DroppedFinding>? droppedFindings = null, string? targetWarning = null)
    {
        var text = new StringBuilder();
        text.AppendLine($"# Rejected: {item.Id} {item.Title}");
        text.AppendLine();
        text.AppendLine(reason);
        text.AppendLine();
        if (findings.Count > 0)
        {
            text.AppendLine("## Findings");
            text.AppendLine();
            foreach (var finding in findings)
            {
                text.AppendLine($"- [{finding.RuleId}] {finding.Message}{(finding.HighRisk ? " (high risk)" : string.Empty)}");
            }

            text.AppendLine();
        }

        if (reviewerFindings is { Count: > 0 })
        {
            text.AppendLine("## Reviewer findings");
            text.AppendLine();
            foreach (var finding in reviewerFindings)
            {
                text.AppendLine($"- {finding}");
            }

            text.AppendLine();
        }

        if (droppedFindings is { Count: > 0 })
        {
            // Not "## Reviewer findings": these are not asked of the implementer. They explain a rejection whose findings were all dropped.
            text.AppendLine("## Reviewer findings dropped by code");
            text.AppendLine();
            foreach (var dropped in droppedFindings)
            {
                text.AppendLine($"- {dropped.Finding} (dropped: {dropped.Reason})");
            }

            text.AppendLine();
        }

        if (decision?.HighRisk == true)
        {
            text.AppendLine("The change touches a risk path, so a person must look at it in any case.");
            text.AppendLine();
        }

        if (targetWarning is not null)
        {
            // Its own section: it is not a finding, so a new attempt is not asked to fix it.
            text.AppendLine("## Gate warning");
            text.AppendLine();
            text.AppendLine(targetWarning);
            text.AppendLine();
        }

        if (report is not null)
        {
            text.AppendLine("## Gate facts");
            text.AppendLine();
            text.Append(report.FactsTable());
        }

        text.AppendLine("## What a person can do");
        text.AppendLine();
        text.AppendLine($"- The branch `{branch}` is kept. Look at it with `git log {branch}` and `git diff {branch}~..{branch}`.");
        text.AppendLine("- The agent run logs are in the numbered folders next to this file, and `runs.jsonl` lists every run.");
        text.AppendLine($"- To try again, delete the branch (`git branch -D {branch}`), improve the task file, and run `autopilot implement {item.Id}`.");
        Directory.CreateDirectory(runFolder);
        await File.WriteAllTextAsync(Path.Combine(runFolder, "REJECTED.md"), text.ToString()).ConfigureAwait(false);
    }
}
