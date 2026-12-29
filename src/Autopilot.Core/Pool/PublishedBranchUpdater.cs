using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;
using Autopilot.Core.Pipeline;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Pool;

/// <summary>One agent run that resolves the conflicts of a merge in progress in <paramref name="worktree"/>. True when it finished.</summary>
public delegate Task<bool> PublishedConflictAgent(string taskId, string worktree, IReadOnlyList<string> conflicts, CancellationToken ct);

/// <summary>What the gate of a conflict update said: <paramref name="Failure"/> is null when it passed, else the failed rules; the warnings come either way.</summary>
public sealed record PublishedGateResult(string? Failure, IReadOnlyList<string> Warnings);

/// <summary>
/// The gate on the merged tree (ADR 0301): <paramref name="baseCommit"/> is the new base, <paramref name="headCommit"/> the merged
/// head, so the change judged is the task's own. It names the rules that failed. A gate that is cut off or times out throws
/// <see cref="GateTimedOutException"/>; the update tries it once more (ADR 0052).
/// </summary>
public delegate Task<PublishedGateResult> PublishedBranchGate(string taskId, string worktree, string baseCommit, string headCommit, CancellationToken ct);

/// <summary>
/// Right before the push (ADR 0288, 0301): switches auto-merge off on the pull request of the branch and stores the decision as off.
/// <paramref name="agentRan"/> is true when an agent resolved a code conflict, so the earlier shipping-risk rating no longer
/// describes the code. Null when it is off (or was never on), else why it could not be switched off; nothing is pushed then.
/// </summary>
public delegate Task<string?> PublishedAutoMergeOff(string taskId, string branch, bool agentRan, CancellationToken ct);

/// <summary>What <see cref="PublishedBranchUpdater.UpdateAsync"/> did.</summary>
/// <param name="Updated">The task's own branch was pushed, so its pull request is updated.</param>
/// <param name="Detail">One line for the log: what happened, or why nothing was pushed.</param>
/// <param name="AgentRan">An agent run resolved (or tried to resolve) a code conflict.</param>
public sealed record PublishedUpdateResult(bool Updated, string Detail, bool AgentRan = false)
{
    /// <summary>Nothing was pushed because the claim of the task source (ADR 0261) is not confirmed.</summary>
    public bool ClaimMissing { get; init; }

    /// <summary>The warnings of the gate (new package reference, flaky tests, red base), when it ran.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The commit that was pushed, when it could be read.</summary>
    public string? PushedHead { get; init; }

    /// <summary>The branch was pushed but storing its head as the pool's own failed: the error text.</summary>
    public string? HeadStoreFailure { get; init; }
}

/// <summary>
/// ADR 0241. Brings a published task's own branch up to date with the base branch, so its open pull request stops
/// conflicting without a new attempt branch or a second pull request. The base is merged into the task branch in a
/// temporary worktree; a conflict only in files that match <c>gate.generatedPaths</c> is resolved by taking the branch's
/// version and running <c>commands.regenerate</c>; a conflict in any other file is given to one agent run on the same
/// branch. The gate runs on the result and the branch is pushed without force. Nothing is pushed when any step fails.
/// </summary>
public sealed class PublishedBranchUpdater(
    GitClient git, AutopilotConfig config, string worktreeRoot, PublishedBranchGate gate,
    PublishedConflictAgent? agent = null, RegenerateRunner? regenerate = null, PushedHeadStore? pushed = null,
    Func<string, CancellationToken, Task<bool>>? confirmClaim = null, PublishedAutoMergeOff? autoMergeOff = null,
    Func<string, CancellationToken, Task<string?>>? precheck = null, Action<string>? log = null,
    Func<string, CancellationToken, Task>? removeWorktree = null)
{
    public async Task<PublishedUpdateResult> UpdateAsync(string taskId, string branch, CancellationToken ct = default)
    {
        // Before anything paid runs: a reason the gate would refuse the update anyway (no or stale triage result).
        try
        {
            if (precheck is not null && await precheck(taskId, ct).ConfigureAwait(false) is { } refused)
            {
                return new PublishedUpdateResult(false, $"the gate would refuse the update: {refused}");
            }
        }
        catch (Exception ex) when (ex is GitException or IOException or SqliteException)
        {
            return new PublishedUpdateResult(false, $"the triage result could not be read before the update: {ex.Message}");
        }

        var remote = config.Remote;
        var baseBranch = config.BaseBranch;
        var branchRef = $"refs/remotes/{remote}/{branch}";
        var baseRef = $"refs/remotes/{remote}/{baseBranch}";
        var fetch = await GitClient.RunAsync(git.RepositoryPath,
            ["fetch", "--quiet", remote, $"+refs/heads/{branch}:{branchRef}", $"+refs/heads/{baseBranch}:{baseRef}"], ct).ConfigureAwait(false);
        if (!fetch.Succeeded)
        {
            return new PublishedUpdateResult(false, $"could not fetch {branch} and {baseBranch} from {remote}: {fetch.Output.Trim()}");
        }

        var path = Path.Combine(worktreeRoot, "pu-" + Guid.NewGuid().ToString("N")[..8]);
        var agentRan = false;
        try
        {
            // One commit for the merge and the gate: a fetch during the agent run moves the ref, and newer commits of the
            // base would then look like changes the task reverted.
            var baseCommit = await git.GetCommitAsync(baseRef, ct).ConfigureAwait(false);
            await git.AddDetachedWorktreeAsync(path, branchRef, ct).ConfigureAwait(false);
            var message = CommitMessages.MergeBase(baseBranch, branch);
            var (head, conflicts) = await git.StartMergeAsync(path, baseCommit, message, ct).ConfigureAwait(false);
            if (head is null)
            {
                if (conflicts.Count == 0)
                {
                    await git.AbortMergeAsync(path, ct).ConfigureAwait(false);
                    return new PublishedUpdateResult(false, $"merging {baseBranch} into {branch} failed without a conflict");
                }

                var generatedPaths = config.Gate?.GeneratedPaths ?? [];
                var generated = conflicts.Where(c => GlobMatcher.IsMatch(c, generatedPaths)).ToList();
                var code = conflicts.Except(generated, StringComparer.Ordinal).ToList();
                foreach (var file in generated)
                {
                    // ours is the task branch: kept when no command regenerates the file.
                    var ours = await GitClient.RunAsync(path, ["checkout", "--ours", "--", file], ct).ConfigureAwait(false);
                    var added = ours.Succeeded ? await GitClient.RunAsync(path, ["add", "--", file], ct).ConfigureAwait(false) : ours;
                    if (!added.Succeeded)
                    {
                        await git.AbortMergeAsync(path, ct).ConfigureAwait(false);
                        return new PublishedUpdateResult(false, $"the generated file {file} could not be resolved: {added.Output.Trim()}");
                    }
                }

                if (code.Count > 0)
                {
                    if (agent is null)
                    {
                        await git.AbortMergeAsync(path, ct).ConfigureAwait(false);
                        return new PublishedUpdateResult(false, $"{string.Join(", ", code)} conflict and no agent is available");
                    }

                    agentRan = true;
                    var resolved = await agent(taskId, path, code, ct).ConfigureAwait(false);
                    if (!resolved || HasConflictMarkers(path, code))
                    {
                        await git.AbortMergeAsync(path, ct).ConfigureAwait(false);
                        return new PublishedUpdateResult(false, $"the agent did not resolve the conflict in {string.Join(", ", code)}", agentRan);
                    }
                }

                await git.CommitAllOrEmptyAsync(path, message, ct, dropRunOutput: true).ConfigureAwait(false);
                if (generated.Count > 0 && config.Commands?.Regenerate is { Count: > 0 } commands)
                {
                    var runner = regenerate ?? ((command, dir, environment, timeout, token) =>
                        Process.ShellRunner.RunAsync(command, dir, timeout, environment, token, config.PassEnvironment));
                    var outcome = await GeneratedFiles.RunAsync(git, commands, path, GateFactsCollector.CommandEnvironment, runner, ct).ConfigureAwait(false);
                    if (outcome.Failures.Count > 0)
                    {
                        return new PublishedUpdateResult(false, outcome.Failures[0], agentRan);
                    }
                }
            }

            // ADR 0301: the full merge gate judges the task's own change, the new base against the merged head.
            var mergedHead = await GitClient.RunAsync(path, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
            if (!mergedHead.Succeeded)
            {
                return new PublishedUpdateResult(false, $"the merged head for the gate could not be read: {mergedHead.Output.Trim()}", agentRan);
            }

            string? failure;
            IReadOnlyList<string> warnings = [];
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var verdict = await gate(taskId, path, baseCommit, mergedHead.StandardOutput.Trim(), ct).ConfigureAwait(false);
                    failure = verdict.Failure;
                    warnings = verdict.Warnings;
                    break;
                }
                catch (GateTimedOutException ex) when (attempt == 0)
                {
                    // ADR 0052: a timeout or a cut-off test run judged nothing, so the gate runs once more, as the ordinary gate does.
                    log?.Invoke($"{taskId}: conflict update gate: {GateTimeout.Reason(ex.Message) ?? ex.Message} The gate runs once more.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A second cut-off or a gate that fails inside is a failed update, so the task is commented and rebuilt.
                    failure = $"the gate could not finish: {ex.Message}";
                    break;
                }
            }

            foreach (var warning in warnings)
            {
                log?.Invoke($"{taskId}: conflict update gate warning {warning}");
            }

            if (failure is not null)
            {
                return new PublishedUpdateResult(false, $"the gate failed after the merge: {failure}", agentRan) { Warnings = warnings };
            }

            // ADR 0261: right before the push, after the merge, the agent run and the gate.
            if (confirmClaim is not null && !await confirmClaim(taskId, ct).ConfigureAwait(false))
            {
                return new PublishedUpdateResult(false, $"the claim on task {taskId} in the task source is not confirmed, so {branch} was not pushed", agentRan) { ClaimMissing = true, Warnings = warnings };
            }

            // ADR 0288, 0301: auto-merge goes off before the head moves, so GitHub cannot merge the new commit unjudged while
            // other tasks of the same look are still being updated. An agent-resolved conflict is told to the person.
            if (autoMergeOff is not null && await autoMergeOff(taskId, branch, agentRan, ct).ConfigureAwait(false) is { } notOff)
            {
                return new PublishedUpdateResult(false, $"nothing was pushed to {branch}: auto-merge could not be switched off: {notOff}", agentRan) { Warnings = warnings };
            }

            var push = await GitClient.RunAsync(path, ["push", "--no-verify", remote, $"HEAD:refs/heads/{branch}"], ct).ConfigureAwait(false);
            string? pushedSha = null;
            string? storeFailure = null;
            if (push.Succeeded && pushed is not null)
            {
                // ADR 0269: the pushed head is the pool's own, so the next conflict look can tell it from a person's commit.
                // The branch is pushed by now, so a store that fails is told, not thrown: the update did not fail.
                // Without the pool's token: a stop that arrives now must not leave the pushed head unrecorded.
                try
                {
                    var pushedHead = await GitClient.RunAsync(path, ["rev-parse", "HEAD"], CancellationToken.None).ConfigureAwait(false);
                    if (pushedHead.Succeeded)
                    {
                        pushedSha = pushedHead.StandardOutput.Trim();
                        pushed.Record(taskId, branch, pushedSha, TimeProvider.System.GetUtcNow());
                    }
                    else
                    {
                        storeFailure = $"the pushed commit could not be read: {pushedHead.Output.Trim()}";
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    storeFailure = ex.Message;
                }
            }

            return push.Succeeded
                ? new PublishedUpdateResult(true, $"{baseBranch} merged into {branch} and pushed", agentRan) { Warnings = warnings, PushedHead = pushedSha, HeadStoreFailure = storeFailure }
                : new PublishedUpdateResult(false, $"the push to {branch} failed: {push.Output.Trim()}", agentRan) { Warnings = warnings };
        }
        catch (Exception ex) when (ex is GitException or IOException)
        {
            return new PublishedUpdateResult(false, ex.Message, agentRan);
        }
        finally
        {
            try
            {
                // A removal that fails after the push is no failure of the update (the push stands).
                await (removeWorktree?.Invoke(path, CancellationToken.None) ?? git.RemoveWorktreeAsync(path, CancellationToken.None)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
            {
                // A leftover temporary worktree is pruned later.
            }
        }
    }

    private static bool HasConflictMarkers(string worktree, IReadOnlyList<string> files) =>
        files.Any(f => Path.Combine(worktree, f) is var full && File.Exists(full)
            && File.ReadLines(full).Any(l => l.StartsWith("<<<<<<< ", StringComparison.Ordinal) || l.StartsWith(">>>>>>> ", StringComparison.Ordinal)));
}
