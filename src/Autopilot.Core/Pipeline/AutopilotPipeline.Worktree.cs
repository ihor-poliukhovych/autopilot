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
    private sealed record CreatedWorktree(
        PromptLibrary.RetryContinuation? Retry, RunCheckpoint? Saved, bool Resolved = false, bool CheckFailed = false, string? Failure = null, bool FromGreen = false, bool BaseRed = false);

    /// <summary>
    /// Creates the worktree and the attempt branch. A retry (pool.retry.continue, a kept attempt branch)
    /// starts from the latest kept branch merged with the base. When that merge conflicts, an implementer run resolves
    /// it, and a build checks the result; what then fails goes to the next implementer round as a finding. Only
    /// a conflict that stays unresolved falls back to a clean start, which drops the checkpoint and keeps the kept branch.
    /// </summary>
    private async Task<CreatedWorktree> CreateWorktreeAsync(
        StepRun run, string branch, string baseCommit, string worktree, string runFolder, ProjectContext context,
        IReadOnlyList<string> findings, RunCheckpoint? saved, CancellationToken ct, DeltaRun? delta = null, bool freshStart = false, bool textChanged = false)
    {
        var id = run.Id;
        DeleteIfExists(Path.Combine(runFolder, RebuildOriginFileName));
        DeleteIfExists(Path.Combine(runFolder, RebuildDroppedRedFileName));
        if (saved is { RedTestUnfinished: true })
        {
            // Half-written red tests must not pass for the red tests: the red-test step runs again on a clean start.
            saved = null;
        }
        else if (freshStart)
        {
            // ADR 0086: the task was rewritten with a fresh budget. The kept attempt branches belong to the old text; they stay
            // unchanged as a reference and the new attempt starts from the base branch.
            saved = null;
            DeleteIfExists(Path.Combine(runFolder, GreenCommitFileName));
            DeleteIfExists(Path.Combine(runFolder, RedCommitFileName));
            var latest = 0;
            while (await _git.BranchExistsAsync($"{branch}-attempt-{latest + 1}", ct).ConfigureAwait(false))
            {
                latest++;
            }

            Write(latest > 0
                ? $"{id}: the task was rewritten as a simpler one with a fresh budget: the attempt starts from {_config.BaseBranch}, not from {branch}-attempt-{latest}; the attempt branches of the old text stay unchanged as a reference"
                : $"{id}: the task was rewritten as a simpler one with a fresh budget: the attempt starts from {_config.BaseBranch}");
        }
        else if ((_config.Pool.Retry.Continue || delta is not null) && !(textChanged && delta is null && await KeptAttemptExistsAsync(branch, ct).ConfigureAwait(false)))
        {
            // A delta attempt always continues the kept branch: the gated head is on it (ADR 0056).
            var attempt = 0;
            while (await _git.BranchExistsAsync($"{branch}-attempt-{attempt + 1}", ct).ConfigureAwait(false))
            {
                attempt++;
            }

            if (attempt > 0)
            {
                var kept = $"{branch}-attempt-{attempt}";
                // The new attempt starts from the last green commit of the kept branch (not from its broken head, and not from base).
                var (start, fromGreen) = await ChooseContinueStartAsync(id, kept, runFolder, ct).ConfigureAwait(false);
                // The red commit named the rejected run's head and has served: this attempt writes its own when a check fails on its head (ADR 0168).
                DeleteIfExists(Path.Combine(runFolder, RedCommitFileName));

                // ADR 0086: a kept branch that changed files outside the task's paths is not merged with the base: it is rebuilt.
                if (delta is null
                    && await RebuildWithoutOutsideFilesAsync(run, branch, kept, start, attempt, baseCommit, worktree, runFolder, findings, ct).ConfigureAwait(false) is { } rebuilt)
                {
                    return rebuilt;
                }

                await _git.AddWorktreeAsync(worktree, branch, start, ct).ConfigureAwait(false);
                var message = CommitMessages.MergeBase(_config.BaseBranch, branch);
                var (head, conflicts) = await _git.StartMergeAsync(worktree, baseCommit, message, ct).ConfigureAwait(false);
                var resolved = false;
                if (head is null && conflicts.Count > 0)
                {
                    delta?.ConflictFiles.UnionWith(conflicts);
                    var resolve = await ResolveConflictsAsync(run.Item, run.Triage, worktree, conflicts, context, ct, delta?.Record.GatedHead).ConfigureAwait(false);
                    if (!resolve.Succeeded && Evals.InfrastructureErrors.ClassifyRun(resolve) is not null)
                    {
                        // The agent could not run, which says nothing about the conflict. The branch holds nothing new.
                        await _git.AbortMergeAsync(worktree, ct).ConfigureAwait(false);
                        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
                        await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                        return new CreatedWorktree(null, saved, Failure: $"The implementer run failed: {resolve.Error}");
                    }

                    if (resolve.Succeeded && !HasConflictMarkers(worktree, conflicts))
                    {
                        await _git.CommitAllOrEmptyAsync(worktree, message, ct, dropRunOutput: true).ConfigureAwait(false);
                        resolved = await _git.IsAncestorAsync(baseCommit, branch, ct).ConfigureAwait(false);
                    }
                }

                if (head is not null || resolved)
                {
                    Write($"{id}: continued from attempt {attempt} ({kept}), merged with {_config.BaseBranch}");
                    await RepairAdrNumbersAsync(id, worktree, start, baseCommit, ct).ConfigureAwait(false);
                    // Setup runs on the merged tree, so the cache key and the installed packages match what the agent works on.
                    if (await RunWorktreeSetupAsync(id, worktree, runFolder, ct).ConfigureAwait(false) is { } setupFailure)
                    {
                        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
                        await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                        return new CreatedWorktree(null, saved, Failure: setupFailure);
                    }

                    var failed = resolved ? await CheckAfterMergeAsync(id, worktree, runFolder, ct).ConfigureAwait(false) : null;
                    if (failed is not null)
                    {
                        await SaveRedCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    }
                    IReadOnlyList<string> open = failed is null ? findings : [.. findings, failed];
                    return new CreatedWorktree(new PromptLibrary.RetryContinuation(attempt, open, Interrupted: saved is not null), saved, resolved, failed is not null, FromGreen: fromGreen);
                }

                await _git.AbortMergeAsync(worktree, ct).ConfigureAwait(false);
                Write($"{id}: could not continue from attempt {attempt} ({kept}): merging {_config.BaseBranch} conflicts and the conflicts were not resolved. Starting clean instead; {kept} keeps the earlier work.");
                await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
                await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                saved = null;
            }
        }

        if (textChanged && delta is null && _config.Pool.Retry.Continue && await KeptAttemptExistsAsync(branch, ct).ConfigureAwait(false))
        {
            // The kept work was made for another text: it can hold what the new text rules out (ADR 0060).
            var number = 0;
            while (await _git.BranchExistsAsync($"{branch}-attempt-{number + 1}", ct).ConfigureAwait(false))
            {
                number++;
            }

            Write($"{id}: the task text changed since attempt {number}; starting clean from {_config.BaseBranch}; {branch}-attempt-{number} keeps the earlier work.");
            saved = null;
        }

        // A clean start has no failed head yet: the red commit of an earlier attempt is not this attempt's.
        DeleteIfExists(Path.Combine(runFolder, RedCommitFileName));
        // Nor are the red tests of an earlier attempt: the new branch does not hold what its red-test step committed.
        RedTestFiles.Delete(runFolder);
        // Without a kept branch the unfinished run had committed nothing; its conversation can still be resumed.
        Write($"{id}: creating worktree on {branch} from {_config.BaseBranch}");
        await _git.AddWorktreeAsync(worktree, branch, baseCommit, ct).ConfigureAwait(false);
        if (await RunWorktreeSetupAsync(id, worktree, runFolder, ct, buildCheck: true).ConfigureAwait(false) is { } failure)
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
            return new CreatedWorktree(null, saved, Failure: failure);
        }

        return new CreatedWorktree(null, saved);
    }

    // The paths the task may change: the Paths a person declared in the text, else what triage expects. Empty when neither is known.
    private static IReadOnlyList<string> AllowedPaths(StepRun run)
    {
        var declared = Pool.PoolTaskHints.PathsFrom(run.Item.Body);
        return declared.Count > 0 ? declared : run.Triage?.WritePaths ?? [];
    }

    /// <summary>
    /// ADR 0086. When the kept branch's diff against its merge base with the base touches files outside the task's paths,
    /// the base is not merged into it (the old code of the 13-file attempt kept conflicting). The branch is
    /// rebuilt: a worktree from the base commit with only the changes to allowed files taken over from the kept branch.
    /// Null when nothing is outside the paths, the paths are unknown, or the rebuild could not be done (the normal merge then runs).
    /// </summary>
    private async Task<CreatedWorktree?> RebuildWithoutOutsideFilesAsync(
        StepRun run, string branch, string kept, string start, int attempt, string baseCommit, string worktree, string runFolder,
        IReadOnlyList<string> findings, CancellationToken ct)
    {
        var id = run.Id;
        var allowed = AllowedPaths(run);
        if (allowed.Count == 0 || await _git.MergeBaseAsync(start, baseCommit, ct).ConfigureAwait(false) is not { } mergeBase)
        {
            return null;
        }

        var changes = await _git.GetChangesAsync(mergeBase, start, ct).ConfigureAwait(false);
        // The mockup the Spec step committed for this task is the harness's own file and is always kept. It is
        // compared as an exact path, never as a glob, so another task's mockup is still dropped.
        var ownMockup = Spec.SpecSection.MockupPath(id);
        // The red-test step wrote these files itself: they are kept even outside the task's paths, or the green step would find them removed.
        var red = await RedTestSnapshot.LoadAsync(runFolder, ct).ConfigureAwait(false);
        var redPaths = red is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : red.Paths.Select(Autopilot.Core.Paths.GlobMatcher.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentPaths = changes.Select(c => Autopilot.Core.Paths.GlobMatcher.Normalize(c.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Allowed(string path) =>
            Autopilot.Core.Paths.GlobMatcher.IsMatch(path, allowed)
            || string.Equals(Autopilot.Core.Paths.GlobMatcher.Normalize(path), ownMockup, StringComparison.OrdinalIgnoreCase)
            // A rename's old path is not a file of the red step even when the name matches: it stays dropped.
            || (redPaths.Contains(Autopilot.Core.Paths.GlobMatcher.Normalize(path)) && currentPaths.Contains(Autopilot.Core.Paths.GlobMatcher.Normalize(path)));
        var dropped = changes
            .SelectMany(c => c.OldPath is { Length: > 0 } old ? new[] { c.Path, old } : [c.Path])
            .Where(p => !Allowed(p)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (dropped.Count == 0)
        {
            return null;
        }

        try
        {
            await _git.AddWorktreeAsync(worktree, branch, baseCommit, ct).ConfigureAwait(false);
            // ADR 0240: re-apply the task's own diff (merge base..kept head, allowed files only) on the current base. No whole
            // file is taken from the kept branch, so what the base changed meanwhile in the same files stays.
            var paths = changes
                .SelectMany(c => c.OldPath is { Length: > 0 } old ? new[] { c.Path, old } : [c.Path])
                .Where(Allowed).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (paths.Count > 0)
            {
                var patch = Path.Combine(Path.GetTempPath(), $"autopilot-rebuild-{Guid.NewGuid():N}.patch");
                try
                {
                    var made = await GitClient.RunAsync(worktree,
                        ["--literal-pathspecs", "diff", "--binary", "--full-index", "--no-color", "--no-ext-diff", GitClient.AllSubmodules, .. GitClient.DiffPrefixes, "-M", $"--output={patch}", mergeBase, start, "--", .. paths], ct).ConfigureAwait(false);
                    if (!made.Succeeded)
                    {
                        throw new GitException($"git diff of the task's own changes failed while rebuilding {branch}: {made.Output}");
                    }

                    if (new FileInfo(patch) is { Exists: true, Length: > 0 })
                    {
                        var applied = await GitClient.RunAsync(worktree, ["apply", "--3way", "--whitespace=nowarn", patch], ct).ConfigureAwait(false);
                        if (!applied.Succeeded)
                        {
                            throw new GitException($"the task's own changes do not apply on {_config.BaseBranch}: {applied.Output.Trim()}");
                        }
                    }
                }
                finally
                {
                    DeleteIfExists(patch);
                }
            }

            await _git.CommitAllOrEmptyAsync(worktree, CommitMessages.Rebuild(_config.BaseBranch, branch, kept), ct, dropRunOutput: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitException or IOException)
        {
            Write($"{id}: the rebuild of {branch} without the files outside the task's paths failed ({ex.Message}); the base is merged as usual");
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
            return null;
        }

        // The guard before the review (ADR 0240) needs the old merge base and the kept head to know what the task's own diff touched.
        await File.WriteAllTextAsync(Path.Combine(runFolder, RebuildOriginFileName), $"{mergeBase}\n{start}\n", ct).ConfigureAwait(false);
        // A red file that the kept branch still had and the rebuilt one lacks is recorded, so the green step can say so. A file the
        // kept branch itself deleted or renamed is not: that was the implementer.
        var lostRed = new List<string>();
        foreach (var path in redPaths.Where(p => !File.Exists(Path.Combine(worktree, p))).Order(StringComparer.Ordinal))
        {
            if ((await GitClient.RunAsync(worktree, ["cat-file", "-e", $"{start}:{path}"], ct).ConfigureAwait(false)).Succeeded)
            {
                lostRed.Add(path);
            }
        }

        if (lostRed.Count > 0)
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, RebuildDroppedRedFileName), string.Join('\n', lostRed) + "\n", ct).ConfigureAwait(false);
        }

        var list = string.Join(", ", dropped);
        Write($"{id}: {kept} changed files outside the task's paths, so {_config.BaseBranch} is not merged into it: {branch} is rebuilt from {_config.BaseBranch} with only the changes to allowed files. Dropped: {list}. {kept} keeps the earlier work unchanged");
        if (await RunWorktreeSetupAsync(id, worktree, runFolder, ct).ConfigureAwait(false) is { } setupFailure)
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
            return new CreatedWorktree(null, null, Failure: setupFailure);
        }

        IReadOnlyList<string> open = [.. findings, $"The earlier attempt changed files outside this task's paths; they were dropped and only the changes to allowed files were kept: {list}. Do not change those files."];
        return new CreatedWorktree(new PromptLibrary.RetryContinuation(attempt, open), null);
    }

    /// <summary>File in the run folder with the output of <c>commands.setup</c> run in the worktree.</summary>
    public const string SetupOutputFileName = "setup.txt";

    /// <summary>Longest time <c>commands.setup</c> may take in the worktree, as in the gate.</summary>
    public static readonly TimeSpan SetupTimeout = TimeSpan.FromMinutes(30);

    // commands.setup in the new worktree, before any agent turn, with the lockfile-keyed cache of the gate.
    // Null when it passed, was skipped or is not configured; else the failure message (an infrastructure error).
    private async Task<string?> RunWorktreeSetupAsync(string id, string worktree, string runFolder, CancellationToken ct, bool buildCheck = false)
    {
        if (await RunSetupCommandAsync(id, worktree, runFolder, ct).ConfigureAwait(false) is { } failure)
        {
            return failure;
        }

        // Only a fresh worktree gets the build check; a continued or rebuilt one already had its build.
        return buildCheck ? await CheckProjectsLoadAsync(id, worktree, runFolder, ct).ConfigureAwait(false) : null;
    }

    /// <summary>File in the run folder with the output of the build run once in the new worktree.</summary>
    public const string WorktreeBuildOutputFileName = "worktree-build.txt";

    // The build command once in the new worktree, before any agent turn (ADR 0216). Only a project-load error (MSB4025 and
    // the like) stops the run: it says the worktree is broken, and no agent can fix that. Any other red build is the task's.
    private async Task<string?> CheckProjectsLoadAsync(string id, string worktree, string runFolder, CancellationToken ct)
    {
        if (_config.Commands?.Build?.Trim() is not { Length: > 0 } command)
        {
            return null;
        }

        if (options.RunWorktreeBuild is null && options.RunSliceCommand is not null)
        {
            return null;
        }

        Write($"{id}: build of the new worktree: {command}");
        var result = options.RunWorktreeBuild is { } run
            ? await run(command, worktree, ct).ConfigureAwait(false)
            : await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return null;
        }

        var code = ProjectLoadErrors.Find(result.Output);
        if (code is null)
        {
            Write($"{id}: the build of the new worktree is red, but with no project-load error; the implementer goes on");
            return null;
        }

        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, WorktreeBuildOutputFileName), result.Output, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The output file is only a record.
        }

        Write($"{id}: the build of the new worktree failed with {code} (output in {WorktreeBuildOutputFileName})");
        var tail = result.Output.Length > 2000 ? result.Output[^2000..] : result.Output;
        return $"{Evals.InfrastructureErrors.SetupFailedMarker}: the build command \"{command}\" failed in the new worktree with {code} (a project could not be loaded), so no agent was run. Output in {Path.Combine(runFolder, WorktreeBuildOutputFileName)}.\n{tail}".Trim();
    }

    private async Task<string?> RunSetupCommandAsync(string id, string worktree, string runFolder, CancellationToken ct)
    {
        var command = _config.Commands?.Setup;
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        Write($"{id}: setup: {command.Trim()}");
        var step = AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Setup);
        SetupOutcome outcome;
        try
        {
            outcome = await SetupStep.RunAsync(command, worktree, ProjectPaths.SetupCacheFolder(_projectRoot, options.DataFolder),
                SetupTimeout, GateFactsCollector.CommandEnvironment, _config.PassEnvironment, ct, options.RunSetup).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            step?.Stop();
            throw;
        }
        catch (Exception ex)
        {
            Write($"{id}: setup failed: {ex.Message}");
            step?.End(false, $"setup could not be run: {ex.Message}");
            return $"{Evals.InfrastructureErrors.SetupFailedMarker}: the command \"{command.Trim()}\" could not be run ({ex.Message}), so no agent was run.";
        }

        if (outcome.Skipped)
        {
            Write($"{id}: setup skipped (cache hit, key {outcome.Key})");
            step?.Skip($"cache hit (key {outcome.Key})");
            return null;
        }

        var output = outcome.Result is { } r ? $"{r.StandardOutput}\n{r.StandardError}".Trim() : string.Empty;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, SetupOutputFileName), output, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The output file is only a record.
        }

        if (outcome.Ok)
        {
            Write($"{id}: setup ran (output in {SetupOutputFileName})");
            step?.End(true, null);
            return null;
        }

        Write($"{id}: setup failed (output in {SetupOutputFileName})");
        step?.End(false, $"setup {(outcome.Result?.TimedOut == true ? "timed out" : "did not succeed")}; output in {Path.Combine(runFolder, SetupOutputFileName)}");
        var tail = output.Length > 2000 ? output[^2000..] : output;
        return $"{Evals.InfrastructureErrors.SetupFailedMarker}: the command \"{command.Trim()}\" {(outcome.Result?.TimedOut == true ? "timed out" : "did not succeed")}, so no agent was run.\n{tail}".Trim();
    }

    /// <summary>One implementer run that resolves, in place, the conflicts of a merge of the base branch.</summary>
    private Task<AgentRunResult> ResolveConflictsAsync(
        WorkItem item, TriageResult triage, string worktree, IReadOnlyList<string> conflicts, ProjectContext context, CancellationToken ct, string? approvedHead = null)
    {
        Write($"{item.Id}: the merge conflicts in {(conflicts.Count > 0 ? string.Join(", ", conflicts) : "unknown files")}; the implementer resolves them");
        var writable = _config.WritablePaths;
        return RunAgentAsync(item.Id, AgentRole.Implementer, worktree,
            PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, blockedPaths: BlockedPaths(), context: context,
                conflicts: new PromptLibrary.MergeConflicts(_config.BaseBranch, conflicts) { ApprovedHead = approvedHead is null ? null : CommitId.Short(approvedHead, 12) }), writable, ct, Runs.AgentRunRoles.Conflicts, images: item.Images);
    }

    /// <summary>
    /// One implementer run that resolves, in place, the conflicts of the base branch merged into the already published branch of a
    /// task (ADR 0241). The merge stays open in <paramref name="worktree"/>; the caller commits it. True when the run succeeded.
    /// </summary>
    public async Task<bool> ResolvePublishedConflictsAsync(WorkItem item, string worktree, IReadOnlyList<string> conflicts, CancellationToken ct)
    {
        if (UnansweredSecurityTask.Check(item, options) is { } hold)
        {
            Write($"{item.Id}: {hold.Reason}");
            return false;
        }

        var triage = new TriageResult(TriageLabel.AgentReady, "Merge the base branch into the published branch of this task", [], RiskLevel.Low);
        var result = await ResolveConflictsAsync(item, triage, worktree, conflicts, Prompts.ProjectContext.Empty, ct).ConfigureAwait(false);
        return result.Succeeded;
    }

    // The build after a resolved conflict. Null when it passes, else the finding for the next implementer round: the work
    // may have been unfinished before the merge, so a red result is no reason to throw it away. The tests are left to the
    // gate, which runs them on this tree anyway and sends a failure back to the implementer (ADR 0069).
    private async Task<string?> CheckAfterMergeAsync(string id, string worktree, string runFolder, CancellationToken ct)
    {
        if (_config.Commands?.Build?.Trim() is not { Length: > 0 } command)
        {
            return null;
        }

        Write($"{id}: after the merge: build ({command})");
        var result = await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return null;
        }

        var file = Path.Combine(runFolder, "merge-build.txt");
        await File.WriteAllTextAsync(file, result.Output, ct).ConfigureAwait(false);
        var finding = $"After a merge conflict with {_config.BaseBranch} was resolved, the build command failed. Fix it (output in {file}).";
        Write($"{id}: {finding}");
        return finding;
    }

    // The bullet lines under "## Findings" and "## Reviewer findings" of a rejected run's REJECTED.md.
}
