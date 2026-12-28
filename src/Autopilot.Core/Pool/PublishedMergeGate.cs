using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Gate.Detectors;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Pool;

/// <summary>The limits of one task for the gate of a conflict update: its own paths (ADR 0061) and its labels.</summary>
public sealed record PublishedGateScope(IReadOnlyList<string>? TaskPaths, IReadOnlyList<string>? Labels);

/// <summary>
/// ADR 0301. The merge gate of a conflict update of a published branch. The change judged is the task's own: the new base
/// commit against the merged head, so a file that came only from the base is not counted. It runs the facts of the gate (build
/// and tests on clean checkouts) and the rules of <see cref="MergeGate"/> (paths, deleted and skipped tests, test count, size),
/// the assertions of existing tests and the security detectors. The rules that read the reviewer's verdict and the
/// self-review are left out: no new review is made, the task was reviewed when it was published.
/// </summary>
public sealed class PublishedMergeGate(
    GitClient git, AutopilotConfig config, IGateFactsCollector facts,
    Func<string, CancellationToken, Task<PublishedGateScope>>? scope = null)
{
    private static readonly string[] NoReviewRules = ["evidence.self-review", MergeGate.ReviewRule];

    /// <summary>Null when the gate passed, else the failed rules, each with its rule id.</summary>
    public async Task<string?> JudgeAsync(string taskId, string worktree, string baseCommit, string headCommit, CancellationToken ct)
    {
        var limits = scope is null ? new PublishedGateScope(null, null) : await scope(taskId, ct).ConfigureAwait(false);
        var triage = new TriageResult(TriageLabel.AgentReady, "Conflict update of a published branch", [], RiskLevel.Low) { TaskPaths = limits.TaskPaths };
        var evidence = new Evidence(taskId, triage, null, null) { Labels = limits.Labels };
        var input = await facts.CollectAsync(taskId, baseCommit, headCommit, evidence, ct).ConfigureAwait(false);
        var decision = MergeGate.Evaluate(input, config);

        var findings = decision.Findings.Where(f => !NoReviewRules.Contains(f.RuleId, StringComparer.Ordinal)).ToList();
        var existing = await ExistingTestsAsync(baseCommit, ct).ConfigureAwait(false);
        findings.AddRange(RedTestGuard.CheckExisting(existing, worktree, [], null).Findings.Where(f => f.RuleId != RedTestGuard.ExistingUnreportedRule));

        var diff = await git.GetDiffAsync(baseCommit, headCommit, ct).ConfigureAwait(false);
        var detected = SecurityDetectorGate.Apply(new GateDecision(GateOutcome.Passed, []), diff, config.Gate.TestPaths);
        findings.AddRange(detected.Findings);

        return findings.Count == 0
            ? null
            : string.Join("; ", findings.Select(f => $"[{f.RuleId}] {f.Message}"));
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
