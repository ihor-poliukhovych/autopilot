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
    private async Task<bool> TrySaveUnfinishedAsync(string id, string worktree)
    {
        try
        {
            var (commit, error) = await _git.TrySaveUnfinishedWorkAsync(worktree, CommitMessages.Unfinished(_config.CommitStyle, id), CancellationToken.None,
                warning => Write($"{id}: {warning}")).ConfigureAwait(false);
            if (commit is not null)
            {
                Write($"{id}: the unfinished work was committed on the task branch");
            }

            // False keeps the folder.
            return error is null;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            Write($"{id}: the unfinished work could not be committed, the folder {worktree} is kept: {ex.Message}");
            return false;
        }
    }

    /// <summary>File in the run folder with the last commit of the task branch whose build and tests passed.</summary>
    public const string GreenCommitFileName = "green-commit.txt";

    // The last green commit: a slice that is done (its build and tests passed), or a head the gate built and tested on a clean
    // checkout. A new attempt after a failure starts from it, so a broken change that came after it is not carried on.
    private async Task SaveGreenCommitAsync(string runFolder, string commit, CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, GreenCommitFileName), commit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only an optimisation of the next attempt: without it that attempt starts from the kept branch.
        }
    }

    // A run that ran out of its time left work that is not finished but good: the next attempt continues from it, so it counts as
    // the commit to start from (an attempt that failed for another reason starts from the last green commit instead).
    internal async Task KeepTimedOutWorkAsync(string? error, string branch, string runFolder, CancellationToken ct)
    {
        if (Pool.AgentTimeout.IsTimeout(error))
        {
            await SaveGreenCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }

    public const string AttemptTextFileName = "attempt-text.txt";

    private static string? ReadAttemptTextHash(string runFolder)
    {
        var path = Path.Combine(runFolder, AttemptTextFileName);
        return File.Exists(path) ? File.ReadAllText(path).Trim() is { Length: > 0 } hash ? hash : null : null;
    }

    private Task<bool> KeptAttemptExistsAsync(string branch, CancellationToken ct) => _git.BranchExistsAsync($"{branch}-attempt-1", ct);

    private static string? ReadGreenCommit(string runFolder)
    {
        var path = Path.Combine(runFolder, GreenCommitFileName);
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>File in the run folder with the last head a check failed on (the gate, the green test, the check after a merge).</summary>
    public const string RedCommitFileName = "red-commit.txt";

    private async Task SaveRedCommitAsync(string runFolder, string commit, CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, RedCommitFileName), commit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without it the next attempt continues from the kept head.
        }
    }

    private static string? ReadRedCommit(string runFolder)
    {
        var path = Path.Combine(runFolder, RedCommitFileName);
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The commit a continued attempt starts from. The last green commit only when a check failed on a commit after it
    /// (the red commit is a descendant of green and an ancestor of the kept head, or the head itself); else the kept head,
    /// which may hold a resolved merge of the base branch and saved unfinished work that no check has judged bad.
    /// </summary>
    private async Task<(string Start, bool FromGreen)> ChooseContinueStartAsync(string id, string kept, string runFolder, CancellationToken ct)
    {
        if (ReadGreenCommit(runFolder) is not { } green
            || await _git.TryGetCommitAsync(kept, ct).ConfigureAwait(false) is not { } keptHead
            || string.Equals(keptHead, green, StringComparison.OrdinalIgnoreCase)
            || !await _git.IsAncestorAsync(green, kept, ct).ConfigureAwait(false))
        {
            return (kept, false);
        }

        if (ReadRedCommit(runFolder) is { } red
            && !string.Equals(red, green, StringComparison.OrdinalIgnoreCase)
            && await _git.TryGetCommitAsync(red, ct).ConfigureAwait(false) is not null
            && await _git.IsAncestorAsync(green, red, ct).ConfigureAwait(false)
            && await _git.IsAncestorAsync(red, kept, ct).ConfigureAwait(false))
        {
            Write($"{id}: starting from the last green commit {Short(green)} of {kept}; a check failed on {Short(red)} after it, and the later commits stay on {kept}");
            return (green, true);
        }

        Write($"{id}: continuing from {kept} at {Short(keptHead)}: no check failed after the green commit {Short(green)}");
        return (kept, false);
    }

    private static string Short(string commit) => commit[..Math.Min(12, commit.Length)];

    /// <summary>
    /// The delta attempt this run is (ADR 0056), or null for the full flow. It needs all of: a gated record with a reason
    /// (a merge conflict noted by the pool, or a text that triage tied to the gated one), earlier review rounds that are
    /// all approvals, and a kept attempt branch that holds the gated head. A record that cannot be used is removed.
    /// </summary>
    private async Task<DeltaRun?> DeltaOfAsync(StepRun run, string branch, string runFolder, string textHash, CancellationToken ct)
    {
        if (await GatedRecord.LoadAsync(runFolder, ct).ConfigureAwait(false) is not { } record)
        {
            return null;
        }

        var reason = record.TextHash == textHash ? record.Reason
            : string.Equals(run.Triage?.SameScopeAs, record.TextHash, StringComparison.Ordinal) ? new DeltaReason(DeltaReason.TextEdit, [])
            : null;
        var attempt = 0;
        while (await _git.BranchExistsAsync($"{branch}-attempt-{attempt + 1}", ct).ConfigureAwait(false))
        {
            attempt++;
        }

        var keptHead = attempt > 0 ? await _git.TryGetCommitAsync($"{branch}-attempt-{attempt}", ct).ConfigureAwait(false) : null;
        if (reason is null || !record.AllApproved || keptHead is null
            || await _git.TryGetCommitAsync(record.GatedHead, ct).ConfigureAwait(false) is null
            || !await _git.IsAncestorAsync(record.GatedHead, keptHead, ct).ConfigureAwait(false))
        {
            if (reason is not null)
            {
                Write($"{run.Id}: the gated head {Short(record.GatedHead)} cannot carry a delta attempt (no kept branch holds it, or its review is not an approval), so the task goes the full way");
            }

            GatedRecord.Delete(runFolder);
            return null;
        }

        return new DeltaRun(record, reason, string.Equals(keptHead, record.GatedHead, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// What the review of a delta attempt reads (ADR 0056): the files that conflicted and changed since the gated head,
    /// and every file that differs both from the gated head and from the merged base (a file other tasks changed and this
    /// task never touched equals the base, and is left out). One of them on a risk path or a protected path, or a
    /// conflict resolved by keeping only this task's version: the whole change.
    /// </summary>
    private async Task<DeltaRead> DeltaScopeAsync(DeltaRun delta, string baseCommit, string head, CancellationToken ct)
    {
        static HashSet<string> Paths(IReadOnlyList<FileChange> changes) =>
            new(changes.SelectMany(c => c.OldPath is { Length: > 0 } old ? new[] { c.Path, old } : [c.Path]), StringComparer.Ordinal);

        var sinceGated = Paths(await _git.GetChangesAsync(delta.Record.GatedHead, head, ct).ConfigureAwait(false));
        var againstBase = Paths(await _git.GetChangesAsync(baseCommit, head, ct).ConfigureAwait(false));
        var files = sinceGated
            .Where(f => againstBase.Contains(f) || delta.ConflictFiles.Contains(f))
            .Order(StringComparer.Ordinal)
            .ToList();
        // A conflicting file that is as it was at the gated head, and differs from the base, was resolved by dropping
        // what the other tasks changed in it. The part since the gated head would not show that, so the whole change is read.
        if (delta.ConflictFiles.FirstOrDefault(f => !sinceGated.Contains(f) && againstBase.Contains(f)) is { } ours)
        {
            return new DeltaRead(true, files, $"the conflict in {ours} was resolved by keeping only this task's version");
        }

        var guarded = _config.RiskPaths.Concat(BlockedPaths()).ToList();
        return files.FirstOrDefault(f => Autopilot.Core.Paths.GlobMatcher.IsMatch(f, guarded)) is { } risky
            ? new DeltaRead(true, files, $"the new part touches {risky}, a risk path or a protected path")
            : new DeltaRead(false, files);
    }

    // The acceptance test statuses of a delta review: the earlier review's, with what the delta review itself gave on top.
    private static IReadOnlyList<AtResult>? MergeAcceptance(IReadOnlyList<AtResult>? earlier, IReadOnlyList<AtResult>? now)
    {
        if (earlier is not { Count: > 0 })
        {
            return now;
        }

        if (now is not { Count: > 0 })
        {
            return earlier;
        }

        var merged = earlier.Select(e => now.FirstOrDefault(n => string.Equals(n.AcceptanceTest, e.AcceptanceTest, StringComparison.Ordinal)) ?? e).ToList();
        merged.AddRange(now.Where(n => !earlier.Any(e => string.Equals(e.AcceptanceTest, n.AcceptanceTest, StringComparison.Ordinal))));
        return merged;
    }

    private async Task MarkImplementedAsync(string branch, string runFolder, SelfReview? selfReview, int reviewRound, CancellationToken ct)
    {
        var head = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
        await RunCheckpoint.UpdateAsync(runFolder,
            c => c with { Session = null, ImplementedHead = head, SelfReview = selfReview, ReviewRound = reviewRound, Review = null }, ct).ConfigureAwait(false);
    }

    // Retry: what the prompt needs when the run continued a kept branch. Saved: the checkpoint of the unfinished run.
    // Resolved: an agent resolved a conflict with the base; CheckFailed: the build failed after that.
    // Failure: the agent could not run, so the run ends and the kept branch waits for the next one.

    private static List<string> ReadPreviousFindings(string rejectedFile)
    {
        var found = new List<string>();
        if (!File.Exists(rejectedFile))
        {
            return found;
        }

        var inFindings = false;
        foreach (var line in File.ReadAllLines(rejectedFile))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inFindings = line is "## Findings" or "## Reviewer findings";
            }
            else if (inFindings && line.StartsWith("- ", StringComparison.Ordinal))
            {
                found.Add(line[2..]);
            }
        }

        return found;
    }
}
