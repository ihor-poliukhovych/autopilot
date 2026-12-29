using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Gate.Detectors;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Paths;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Pool;

/// <summary>
/// ADR 0301. The merge gate of a conflict update of a published branch. The change judged is the task's own: the new base
/// commit against the merged head, so a file that came only from the base is not counted. It runs the facts of the gate (build
/// and tests on clean checkouts) and the rules of <see cref="MergeGate"/> (paths, deleted and skipped tests, test count, size),
/// the assertions of existing tests and the security detectors. The rules that read the reviewer's verdict and the
/// self-review are left out: no new review is made, the task was reviewed when it was published.
/// </summary>
public sealed class PublishedMergeGate(
    GitClient git, AutopilotConfig config, IGateFactsCollector facts,
    TriageStore triages, Func<string, CancellationToken, Task<WorkItem?>> workItem, Func<string, string>? runFolder = null)
{
    private static readonly string[] NoReviewRules = ["evidence.self-review", MergeGate.ReviewRule];

    /// <summary>
    /// Null when the stored triage result can be used, else why not. As in the pipeline, no stored triage, or one made for
    /// another text of the task, means no gate: the task's paths and slices are unknown. It is asked before the paid agent run.
    /// </summary>
    public async Task<string?> CheckTriageAsync(string taskId, CancellationToken ct) =>
        (await LoadTriageAsync(taskId, ct).ConfigureAwait(false)).Failure;

    private async Task<(TriageResult? Triage, WorkItem? Item, string? Failure)> LoadTriageAsync(string taskId, CancellationToken ct)
    {
        var record = await triages.LoadRecordAsync(taskId, ct).ConfigureAwait(false);
        if (record?.Result is not { } triage)
        {
            return (null, null, $"[evidence.triage] the stored triage result of task {taskId} cannot be read, so its paths and size limits are unknown");
        }

        var item = await workItem(taskId, ct).ConfigureAwait(false);
        if (item is not null && !string.Equals(record.TextHash, TriageStore.TextHash(item), StringComparison.Ordinal))
        {
            return (null, item, $"[evidence.triage] {Autopilot.Core.Triage.StaleTriageText.Message(taskId)}");
        }

        return (triage, item, null);
    }

    /// <summary>Passed (no failure), or the failed rules, each with its rule id; the warnings of the gate are in both cases.</summary>
    public async Task<PublishedGateResult> JudgeAsync(string taskId, string worktree, string baseCommit, string headCommit, CancellationToken ct)
    {
        var (triage, item, failure) = await LoadTriageAsync(taskId, ct).ConfigureAwait(false);
        if (triage is null)
        {
            return new PublishedGateResult(failure, []);
        }

        var evidence = new Evidence(taskId, TaskScope.WithDeclaredPaths(triage, item?.Body), null, null) { Labels = item?.Labels };
        if (runFolder is not null)
        {
            evidence = evidence with { UnchangedRedTests = await RedTestFiles.ForGateAsync(git, config, runFolder(taskId), baseCommit, headCommit, ct).ConfigureAwait(false) };
        }

        var input = await facts.CollectAsync(taskId, baseCommit, headCommit, evidence, ct).ConfigureAwait(false);
        if (input.Tests.TestsCutOff)
        {
            // ADR 0052: a cut-off test run judged nothing. The update tries the gate once more; a second cut-off is a failure.
            throw GateTimedOutException.CutOff(input.Tests.Log);
        }

        var decision = MergeGate.Evaluate(input, config);

        var warnings = decision.Warnings.ToList();
        var findings = decision.Findings.Where(f => !NoReviewRules.Contains(f.RuleId, StringComparer.Ordinal)).ToList();
        var existing = await ExistingTestsAsync(baseCommit, ct).ConfigureAwait(false);
        var existingCheck = RedTestGuard.CheckExisting(existing, worktree, [], null);
        // "Not named in the doubts" is left out: no implementer report exists here, so it would be said of every changed test.
        findings.AddRange(existingCheck.Findings.Where(f => f.RuleId != RedTestGuard.ExistingUnreportedRule));

        var diff = await git.GetDiffAsync(baseCommit, headCommit, ct).ConfigureAwait(false);
        var detected = SecurityDetectorGate.Apply(new GateDecision(GateOutcome.Passed, []), diff, config.Gate.TestPaths);
        findings.AddRange(detected.Findings);
        warnings.AddRange(detected.Warnings);

        return new PublishedGateResult(
            findings.Count == 0 ? null : string.Join("; ", findings.Select(f => $"[{f.RuleId}] {f.Message}")),
            [.. warnings.Select(w => $"[{w.RuleId}] {w.Message}")]);
    }

    private async Task<RedTestSnapshot> ExistingTestsAsync(string commit, CancellationToken ct)
    {
        var testPaths = RedTestPlan.TestPaths(config);
        var files = new List<KeyValuePair<string, string>>();
        foreach (var path in await git.ListAllFilesAtAsync(commit, ct).ConfigureAwait(false))
        {
            if (!GlobMatcher.IsMatch(path, testPaths))
            {
                continue;
            }

            try
            {
                var content = await git.ReadFileAtAsync(commit, path, ct).ConfigureAwait(false);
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
}
