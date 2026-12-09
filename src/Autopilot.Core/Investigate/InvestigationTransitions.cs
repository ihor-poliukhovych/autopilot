using Autopilot.Core.Tasks;

namespace Autopilot.Core.Investigate;

/// <summary>
/// The state transitions after an investigation (ADR 0133). A task triaged as <see cref="TaskKind.Investigate"/> waits as
/// <c>needs-human</c>; the report replaces that triage result with one of three:
/// <list type="bullet">
/// <item><c>needs-human</c> with the question and its options (a person decides),</item>
/// <item><c>needs-human</c> with a recommended one-click <c>close</c> option (no change is needed; Autopilot never closes a tracker item by itself),</item>
/// <item><c>agent-ready</c> with the report's acceptance criteria and write paths (the brief reaches the implementer, see <see cref="InvestigationStore.WithBrief"/>).</item>
/// </list>
/// The result is a plain <see cref="TaskKind.Change"/>, so the task is investigated once and then follows the normal flow.
/// </summary>
public static class InvestigationTransitions
{
    public const string KeepOpenOption = "Keep the task open";
    public const string CloseOption = "Close the task: no change is needed";

    /// <summary>The triage result a task gets from its report.</summary>
    public static TriageResult Apply(InvestigationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        switch (report.Outcome)
        {
            case InvestigationOutcome.AgentReady:
                return new TriageResult(TriageLabel.AgentReady, report.Answer, report.AcceptanceCriteria, report.Risk, [], null, null, report.WritePaths);

            case InvestigationOutcome.Close:
                var reason = $"Investigated: {report.Answer} {report.CloseReason}".TrimEnd();
                return new TriageResult(TriageLabel.NeedsHuman, reason, [], RiskLevel.Low,
                    [CloseOption, KeepOpenOption], 1, null, null, null, false, null, false,
                    [OptionAction.Close, OptionAction.Keep]);

            default:
                return new TriageResult(TriageLabel.NeedsHuman, report.Question, [], report.Risk,
                    report.DecisionOptions, report.Recommended, null, null, null, false, null, false,
                    [.. report.DecisionOptions.Select(_ => OptionAction.Keep)]);
        }
    }

    /// <summary>
    /// True when the task still has to be investigated on its own: triage called it an investigation, the project has the
    /// investigation on, and no report exists for the current text of the task (a person's re-run goes through
    /// <c>autopilot investigate</c>). A task whose text changed after its report is investigated again.
    /// </summary>
    public static bool IsDue(bool enabled, TaskKind kind, string? reportTextHash, string textHash) =>
        enabled && kind == TaskKind.Investigate && !string.Equals(reportTextHash, textHash, StringComparison.Ordinal);
}
