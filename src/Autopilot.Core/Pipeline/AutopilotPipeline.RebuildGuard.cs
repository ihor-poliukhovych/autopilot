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
    /// <summary>File in the run folder naming the old merge base and the kept head of a rebuilt attempt (ADR 0240).</summary>
    public const string RebuildOriginFileName = "rebuild-origin.txt";

    /// <summary>File in the run folder listing the red test files a rebuild did not bring over, one path per line.</summary>
    public const string RebuildDroppedRedFileName = "rebuild-dropped-red.txt";

    // A red file the rebuild of the attempt dropped was not removed by the implementer: the finding says so.
    internal static async Task<IReadOnlyList<GateFinding>> ExplainRebuildDropsAsync(StepRun run, List<GateFinding> guard, CancellationToken ct)
    {
        var marker = Path.Combine(run.RunFolder, RebuildDroppedRedFileName);
        if (!File.Exists(marker) || guard.Count == 0)
        {
            return guard;
        }

        var dropped = (await File.ReadAllLinesAsync(marker, ct).ConfigureAwait(false)).Where(l => l.Length > 0).ToList();
        var result = new List<GateFinding>();
        foreach (var finding in guard)
        {
            var path = finding.RuleId is RedTestGuard.DeletedRule or RedTestGuard.RemovedRule
                ? dropped.FirstOrDefault(d => finding.Message.Contains(d, StringComparison.OrdinalIgnoreCase))
                : null;
            result.Add(path is null
                ? finding
                : new GateFinding(finding.RuleId,
                    $"The rebuild of the attempt dropped the red test file {path}; the implementer did not remove it. ({finding.Message})"));
        }

        return result;
    }

    /// <summary>
    /// ADR 0240. After a rebuild, a change that removes lines the base added after the old attempt's merge base, in lines the
    /// task's own diff did not touch, is a pipeline defect: it undoes other tasks' merged work. Returns the files, empty when
    /// there is none, the attempt was not rebuilt, or the head does not contain the base (then every later base change would look removed).
    /// </summary>
    private async Task<IReadOnlyList<string>> FindRevertedBaseWorkAsync(StepRun run, CancellationToken ct)
    {
        var marker = Path.Combine(run.RunFolder, RebuildOriginFileName);
        if (!File.Exists(marker))
        {
            return [];
        }

        var lines = (await File.ReadAllTextAsync(marker, ct).ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
        {
            return [];
        }

        var (oldBase, keptHead) = (lines[0], lines[1]);
        string head;
        try
        {
            head = await _git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            if (!await _git.IsAncestorAsync(run.BaseCommit, head, ct).ConfigureAwait(false))
            {
                return [];
            }

            var files = (await _git.GetChangesAsync(run.BaseCommit, head, ct).ConfigureAwait(false))
                .Where(c => c.Kind is not Gate.FileChangeKind.Added)
                .Select(c => c.OldPath is { Length: > 0 } old ? old : c.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            var reverted = new List<string>();
            foreach (var file in files)
            {
                var removed = ChangedLines(await _git.GetDiffAsync(run.BaseCommit, head, [file], ct).ConfigureAwait(false), '-');
                if (removed.Count == 0)
                {
                    continue;
                }

                var inOldBase = new HashSet<string>(
                    (await TryReadAsync(oldBase, file, ct).ConfigureAwait(false)).Split('\n').Select(l => l.TrimEnd('\r')), StringComparer.Ordinal);
                var ownDiff = await _git.GetDiffAsync(oldBase, keptHead, [file], ct).ConfigureAwait(false);
                var touched = new HashSet<string>(ChangedLines(ownDiff, '-').Concat(ChangedLines(ownDiff, '+')), StringComparer.Ordinal);
                if (removed.Any(l => !inOldBase.Contains(l) && !touched.Contains(l)))
                {
                    reverted.Add(file);
                }
            }

            return reverted;
        }
        catch (GitException ex)
        {
            Write($"{run.Id}: the check for reverted work of {_config.BaseBranch} could not run: {ex.Message}");
            return [];
        }
    }

    private async Task<string> TryReadAsync(string commit, string file, CancellationToken ct)
    {
        try
        {
            return await _git.ReadFileAtAsync(commit, file, ct).ConfigureAwait(false);
        }
        catch (GitException)
        {
            return string.Empty;
        }
    }

    // The non-blank lines a unified diff removes ('-') or adds ('+'), without the file header lines.
    private static List<string> ChangedLines(string diff, char sign) =>
        [.. diff.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 1 && l[0] == sign && !l.StartsWith(new string(sign, 3), StringComparison.Ordinal))
            .Select(l => l[1..])
            .Where(l => l.Trim().Length > 0)];

    /// <summary>
    /// Runs before any review of a head. A defect is named with its files; the implementer gets one fix round with the list as
    /// an open finding, and the reviewer does not read a head that still reverts the base's work (the task is rejected).
    /// </summary>
    private async Task<ImplementResult?> GuardAgainstRevertsAsync(StepRun run, CancellationToken ct, bool allowFix = true)
    {
        var files = await FindRevertedBaseWorkAsync(run, ct).ConfigureAwait(false);
        if (files.Count == 0)
        {
            return null;
        }

        var list = string.Join(", ", files);
        var finding = $"Pipeline defect: this change removes lines that {_config.BaseBranch} added after the earlier attempt started, in lines the task's own change did not touch: {list}. Restore them; keep only the task's own changes.";
        Write($"{run.Id}: defect: {finding}");
        if (allowFix && await TryTakeFixRoundAsync(run, ct).ConfigureAwait(false))
        {
            var writable = _config.WritablePaths;
            var fix = await RunAgentAsync(run.Id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, _config.Commands, [finding], run.Context, blockedPaths: BlockedPaths(), alwaysRunTests: _config.Gate.AlwaysRunTests), writable, ct, round: run.ReviewRound + 1, images: run.Item.Images).ConfigureAwait(false);
            if (fix.Succeeded)
            {
                await _git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(_config, run.Item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
                files = await FindRevertedBaseWorkAsync(run, ct).ConfigureAwait(false);
                if (files.Count == 0)
                {
                    return null;
                }

                list = string.Join(", ", files);
            }
        }

        return await RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Rejected,
            $"Pipeline defect: the change reverts work that {_config.BaseBranch} had merged, in files the task did not change: {list}. The reviewer did not run for this head.").ConfigureAwait(false);
    }
}
