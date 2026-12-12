using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    private static string Excerpt(string text) => text.Length <= 2000 ? text : text[..2000] + "...";

    public static string Report(PoolRunResult result, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(result);
        var text = new StringBuilder();
        text.AppendLine("# Pool report");
        text.AppendLine();
        text.AppendLine($"Finished {at:yyyy-MM-dd HH:mm} UTC." + (result.Unattended ? " Ran without a person (unattended)." : string.Empty));
        if (result.StoppedBecause is not null)
        {
            text.AppendLine();
            text.AppendLine($"**{result.StoppedBecause}**");
        }

        text.AppendLine();
        text.AppendLine($"Merges without review: {MergesWithoutVerdict(result).ToString(CultureInfo.InvariantCulture)} (target 0)");
        Section(text, "Done (drafts waiting for a person)", result.Done.Select(r => $"{r.WorkItemId}: {r.Message}{Where(r)}"));
        Section(text, "Rejected", result.Rejected.Select(r => $"{r.WorkItemId}: {r.Message}{Where(r)}"));
        Section(text, "Needs a person", result.NeedsHuman.Select(r => $"{r.WorkItemId}: {r.Message}"));
        Section(text, "Parked for a person", result.Parked.Select(p => $"{p.WorkItemId}: {p.Reason}" + (p.Category is not null ? $" [{p.Category}]" : string.Empty)));
        Section(text, "Decisions of the pool master", result.Decisions.Where(d => !d.SelfAnsweredForHuman).Select(d => $"{d.WorkItemId} ({d.Kind}): {d.Answer}. Why: {d.Reason}"));
        Section(text, "Answered in Autopilot mode", result.Decisions.Where(d => d.SelfAnsweredForHuman).Select(d => $"{d.WorkItemId} [{d.Category ?? "other"}]: {d.Answer}. Why: {d.Reason}"));
        Section(text, "Bugs found in Autopilot", result.Bugs);
        Section(text, "Interrupted earlier (the run died, the task was tried again)", result.Recovered.Select(id => $"{id}: no sign of life from the earlier run."));
        Section(text, "Cleaned up after a run that died", result.CleanedUp);
        Section(text, "Not reached", result.NotReached);
        text.AppendLine();
        text.AppendLine($"Agent runs used: {result.AgentRuns.ToString(CultureInfo.InvariantCulture)}.");
        return text.ToString();
    }

    /// <summary>
    /// Done results with no gate decision (null) or a decision that is not an approval. The gate rejects a change
    /// without a reviewer verdict, so an approving decision proves both verdicts exist. The target is 0.
    /// </summary>
    public static int MergesWithoutVerdict(PoolRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Done.Count(NoApprovingVerdict);
    }

    private static bool NoApprovingVerdict(ImplementResult r) => r.Decision is null || r.Decision.Outcome != Gate.GateOutcome.Passed;

    private static string Where(ImplementResult r) =>
        r.Location is not null ? $" (files: {r.Location})" : r.BranchName is not null ? $" (branch: {r.BranchName})" : string.Empty;

    private static void Section(StringBuilder text, string title, IEnumerable<string> lines)
    {
        var list = lines.ToList();
        text.AppendLine();
        text.AppendLine($"## {title} ({list.Count})");
        text.AppendLine();
        if (list.Count == 0)
        {
            text.AppendLine("None.");
            return;
        }

        foreach (var line in list)
        {
            text.AppendLine($"- {line.ReplaceLineEndings(" ")}");
        }
    }
}
