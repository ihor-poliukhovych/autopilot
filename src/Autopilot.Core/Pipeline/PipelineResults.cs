using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

public sealed record TriageItemResult(string WorkItemId, string Title, TriageResult? Triage, string? Error)
{
    /// <summary>How many local answers (comments written in Autopilot, answered questions) the triage prompt carried; null when the source keeps none (local tasks).</summary>
    public int? LocalAnswerCount { get; init; }

    /// <summary>The result is still a question that a person answered already, although triage was run again with the answer.</summary>
    public bool AskedAgain { get; init; }

    public bool Succeeded => Triage is not null;
}

public enum ImplementOutcome
{
    /// <summary>The gate passed and the publisher made a draft. Waiting for a person.</summary>
    Published,

    /// <summary>The gate or the harness rejected the change. The branch is kept for a person.</summary>
    Rejected,

    /// <summary>The item has no triage, or triage said needs-human.</summary>
    NotReady,

    NotFound,

    /// <summary>Something broke (git, an agent run, the publisher). The message says what.</summary>
    Failed,
}

public sealed record ImplementResult(
    string WorkItemId,
    ImplementOutcome Outcome,
    string Message,
    string? BranchName = null,
    string? Location = null,
    GateDecision? Decision = null,
    AgentFailureKind? Kind = null)
{
    /// <summary>
    /// Set on a rejected run that another agent round cannot help (ADR 0052): the reviewer's finding is still open and the
    /// implementer left the branch as it was, or said itself that it could not fix it. The pool parks the task with this
    /// text for a person instead of starting a new attempt.
    /// </summary>
    public string? PersonReason { get; init; }

    /// <summary>
    /// Set on a rejected run whose fix round changed nothing twice and whose implementer gave its reason (ADR 0239). It names the
    /// open finding and the reason. The pool parks the task with <c>ParkCode.CannotFix</c>, which shows as a question.
    /// </summary>
    public string? QuestionReason { get; init; }

    /// <summary>The commit the gate judged, kept on the run so a later merge can tell whether a person changed the branch after it.</summary>
    public string? HeadCommit { get; init; }

    /// <summary>
    /// Set on a failed run whose tests failed after the base merge only in files the task did not touch, and fail the same
    /// way on a clean base worktree (ADR 0086). The pool parks the task with <c>ParkCode.BaseRed</c> instead of retrying.
    /// </summary>
    public string? BaseRedReason { get; init; }

    /// <summary>
    /// Set on a rejected run whose only findings are changed or removed assertions of existing tests (ADR 0203, 0285): the text lists each change.
    /// The pool parks the task with <c>ParkCode.AssertionChanges</c> for a person to approve instead of retrying.
    /// </summary>
    public string? AssertionChangeReason { get; init; }

    /// <summary>
    /// Set on a failed run whose pull request text was refused because it holds a secret (ADR 0325): the reason names the part, never
    /// the value. A new attempt would meet the same refusal, so the pool parks the task with <c>ParkCode.PublishRefused</c> and uses no retry.
    /// </summary>
    public string? PublishRefusedReason { get; init; }

    /// <summary>
    /// The result of a publish that did not succeed. A refused text (ADR 0325) is not a failure to retry: nothing was pushed and the
    /// same text would be refused again, so it carries <see cref="PublishRefusedReason"/>.
    /// </summary>
    public static ImplementResult PublishFailed(string id, PublishResult published, string? branch, string? runFolder, GateDecision decision) =>
        published.Refused
            ? new ImplementResult(id, ImplementOutcome.Failed, $"The gate passed but publishing was refused: {published.Error}", branch, runFolder, decision) { PublishRefusedReason = published.Error }
            : new ImplementResult(id, ImplementOutcome.Failed, $"The gate passed but publishing failed: {published.Error}", branch, runFolder, decision);

    /// <summary>How a person approves a change held for its assertions, whichever command ran the task.</summary>
    public static string ApproveHint(string id) =>
        $"To approve: run 'autopilot pool approve-assertions {id}' or use \"Approve these assertion changes\" in the Inbox";

    /// <summary>
    /// The warning that holds a published change for a person: <c>paths.needs-person</c> (ADR 0258: it touches a path that always
    /// needs one), <c>security.answered-hold</c> (ADR 0307) or <c>evidence.tests-not-run</c> (ADR 0336), so its pull request waits for a person's review. Null for any other result.
    /// </summary>
    public GateFinding? NeedsPersonHold =>
        Outcome == ImplementOutcome.Published ? Decision?.Warnings.FirstOrDefault(w => w.RuleId is "paths.needs-person" or PullRequests.AutoMergeRules.AnsweredSecurityRule or MergeGate.TestsNotRunRule) : null;
}

/// <summary>What one build or test command run after a slice gave: whether it passed and its output.</summary>
public sealed record SliceCommandResult(bool Succeeded, string Output);

public sealed record RunSummary(
    IReadOnlyList<TriageItemResult> Triage,
    IReadOnlyList<ImplementResult> Implemented,
    IReadOnlyList<string> Skipped);
