using System.Text.RegularExpressions;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>The state of one dot on the step strip of a Pipeline card.</summary>
public static class DotState
{
    public const string Done = "done";
    public const string Pending = "pending";
    public const string Current = "current";
    public const string Problem = "problem";

    /// <summary>Stopped by a usage limit: shown in the amber pause style, not as a problem.</summary>
    public const string Paused = "paused";
}

/// <summary>What the dot-state function needs to know about one work item. Plain values, so it is easy to test.</summary>
public sealed record PipelineInput(
    string? TrackerState = null,
    IReadOnlyList<string>? Labels = null,
    string? TriageLabel = null,
    bool HasRun = false,
    string? RunOutcome = null,
    string? GateVerdict = null,
    string? HumanDecision = null,
    bool JobActive = false,
    bool InPool = false,
    bool StoppedByUsageLimit = false,
    ParkedTask? Parked = null,
    string? RunMessage = null,
    bool DraftFilesMissing = false);

/// <summary>One dot: the stage name and its state.</summary>
public sealed record PipelineDot(string Step, string State);

/// <summary>
/// What the Pipeline card needs: the dots, the outside-autopilot flag, the release and the action-due flag.
/// <see cref="ActionLabel"/> says what to do or what is wrong. When that is a long text, <see cref="ActionShort"/> is the
/// one word for the NEXT column. <see cref="ActionHint"/> says what unparks a parked task.
/// </summary>
public sealed record PipelineCard(IReadOnlyList<PipelineDot> Dots, bool OutsideAutopilot, string? Release, bool ActionDue, string? ActionLabel, IReadOnlyList<string> Labels, IReadOnlyList<PipelineStage>? Stages = null, PipelineDetail? Detail = null, bool HasSystemDiff = false, bool ByPool = false, string? Cost = null, string? ActionShort = null, string? ActionHint = null);

/// <summary>One field of the detail meta line: its text and an optional link.</summary>
public sealed record PipelineMetaPart(string Text, string? Href = null);

/// <summary>The meta line, Result and Note of the detail panel. Result and Note are a dash when there is no data.</summary>
public sealed record PipelineDetail(IReadOnlyList<PipelineMetaPart> Meta, string Result, string Note, IReadOnlyList<PipelineLogGroup>? Log = null);

/// <summary>One log line. A field with no data is null; a link is set only when one is known.</summary>
public sealed record PipelineLogLine(string? Time, string? Actor, string? Step, string? State, string? Message, string? Href = null, bool Problem = false, string? LogDir = null);

/// <summary>The log lines of one stage with the stage's time range (null parts when unknown).</summary>
public sealed record PipelineLogGroup(string Stage, string? From, string? To, IReadOnlyList<PipelineLogLine> Lines);

/// <summary>
/// One sub-step (chip) of a stage: its state (pending, current, done, problem or off), how long it took, and when
/// it started while it runs (the page counts the time from there).
/// </summary>
public sealed record PipelineSubStep(string Name, string State, string? Time = null, DateTimeOffset? Since = null);

/// <summary>One stage node of the detail stepper: its state follows the dot (null in a live overlay: keep the dot), plus its sub-steps.</summary>
public sealed record PipelineStage(string Step, string? State, IReadOnlyList<PipelineSubStep> SubSteps);

public static class PipelineSteps
{
    /// <summary>
    /// Maps the dots to the stage list of the detail stepper. A stage keeps its dot state; its chips are our own
    /// pipeline's steps, pending here. The panel loads the live chips of the selected task (<see cref="PipelineLiveSteps"/>).
    /// </summary>
    public static IReadOnlyList<PipelineStage> Stages(IReadOnlyList<PipelineDot> dots) =>
        Steps.Select(step => new PipelineStage(
            step,
            dots.FirstOrDefault(d => d.Step == step)?.State ?? DotState.Pending,
            (PipelineLiveSteps.DefaultChips.TryGetValue(step, out var names) ? names : [])
                .Select(n => new PipelineSubStep(n, DotState.Pending)).ToList())).ToList();

    public static readonly string[] Steps = ["Start", "Qualify", "Implement", "Merge", "Verify dev", "Verify prod", "Done"];

    public const string ReleasePrefix = "release:";
    public const string VerifiedDev = "verified:dev";
    public const string VerifiedProd = "verified:prod";

    /// <summary>
    /// The card of one list entry; <paramref name="jobActive"/> says whether an implement job is running for it,
    /// <paramref name="parked"/> is the pool's park of it, and <paramref name="draftFilesMissing"/> says that the files of
    /// its published draft are gone.
    /// </summary>
    public static PipelineCard CardOf(WorkItemListEntry item, bool jobActive, int eventCount = 0, bool hasSystemDiff = false, bool byPool = false, decimal? costUsd = null, ParkedTask? parked = null, bool draftFilesMissing = false)
    {
        var run = item.LastRun;
        var input = new PipelineInput(
            item.State, item.Labels, item.Triage?.Label, run is not null, run?.Outcome, run?.GateVerdict,
            run?.HumanDecision?.ToString().ToLowerInvariant(), jobActive, item.InPool, run?.StoppedByUsageLimit == true,
            parked, run?.Message, draftFilesMissing);
        var dots = Dots(input);
        var action = ActionOf(input, dots);
        var detail = DetailOf(item, eventCount);
        // A parked task says why it is parked and what unparks it, ahead of any older triage or run text.
        if (action.Hint is not null)
        {
            detail = detail with { Note = $"{action.Label}. {action.Hint} Park reason: {parked!.Reason}" };
        }

        return new PipelineCard(dots, IsOutsideAutopilot(input), ReleaseOf(item.Labels), action.Due, action.Label, item.Labels ?? [], Stages(dots), detail, hasSystemDiff && run is not null, byPool || item.InPool, costUsd is { } cost ? PipelineRunView.FormatCost(cost) : null, action.Short, action.Hint);
    }

    /// <summary>
    /// The meta line, Result and Note from data the app has. A field with no data is left out. The tracker name and a
    /// pull request link are not in the list data, so the link is the task's own URL.
    /// </summary>
    public static PipelineDetail DetailOf(WorkItemListEntry item, int eventCount)
    {
        var run = item.LastRun;
        var meta = new List<PipelineMetaPart>();
        if (!string.IsNullOrWhiteSpace(item.State)) meta.Add(new PipelineMetaPart(item.State!));
        if (!string.IsNullOrWhiteSpace(item.AssignedTo)) meta.Add(new PipelineMetaPart(item.AssignedTo!));
        if (!string.IsNullOrWhiteSpace(item.Url)) meta.Add(new PipelineMetaPart("Open task", item.Url));
        if (eventCount > 0) meta.Add(new PipelineMetaPart($"{eventCount} event{(eventCount == 1 ? "" : "s")}"));
        if (run is not null) meta.Add(new PipelineMetaPart($"last activity {run.FinishedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC"));

        var result = run is null ? "" : string.Join(" · ", new[]
        {
            run.OutcomeText,
            string.IsNullOrEmpty(run.GateVerdict) ? null : $"gate {run.GateVerdict}",
            run.HumanDecision is { } d ? $"person {d.ToString().ToLowerInvariant()}" : null,
        }.Where(x => !string.IsNullOrEmpty(x)));
        var note = !string.IsNullOrWhiteSpace(item.Triage?.Reason) ? item.Triage!.Reason
            : run is { StoppedByUsageLimit: true } ? run.OutcomeText : run?.Message ?? "";
        return new PipelineDetail(meta, result.Length > 0 ? result : "–", string.IsNullOrWhiteSpace(note) ? "–" : note, LogOf(item));
    }

    static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") + " UTC";

    /// <summary>
    /// The log by stage, built only from the last run: Implement holds the run outcome and the gate verdict, Merge
    /// holds the person's decision. A group with no lines is left out; no run gives an empty log.
    /// </summary>
    public static IReadOnlyList<PipelineLogGroup> LogOf(WorkItemListEntry item)
    {
        var run = item.LastRun;
        if (run is null) return [];
        var groups = new List<PipelineLogGroup>();

        var implement = new List<PipelineLogLine>();
        if (!string.IsNullOrWhiteSpace(run.Outcome))
            implement.Add(run.StoppedByUsageLimit
                ? new PipelineLogLine(Stamp(run.StartedAt), "agent", "Implement", DotState.Paused, run.OutcomeText)
                : new PipelineLogLine(Stamp(run.StartedAt), "agent", "Implement", run.Outcome,
                    string.IsNullOrWhiteSpace(run.Message) ? null : run.Message));
        if (!string.IsNullOrWhiteSpace(run.GateVerdict))
            implement.Add(new PipelineLogLine(Stamp(run.FinishedAt), "gate", "Gate", run.GateVerdict, null));
        if (implement.Count > 0) groups.Add(new PipelineLogGroup("Implement", Stamp(run.StartedAt), Stamp(run.FinishedAt), implement));

        if (run.HumanDecision is { } d)
        {
            var at = run.HumanDecidedAt is { } t ? Stamp(t) : null;
            groups.Add(new PipelineLogGroup("Merge", at, at,
                [new PipelineLogLine(at, "person", "Decision", d.ToString().ToLowerInvariant(), null)]));
        }
        return groups;
    }

    /// <summary>
    /// An item that never went through the tool: no run and no triage. A job that is running, a pool entry or a park
    /// also counts as going through the tool.
    /// </summary>
    public static bool IsOutsideAutopilot(PipelineInput i) =>
        !i.HasRun && string.IsNullOrEmpty(i.TriageLabel) && !i.JobActive && !i.InPool && i.Parked is null;

    /// <summary>The release of an item: the name in its <c>release:&lt;name&gt;</c> label, or null.</summary>
    public static string? ReleaseOf(IReadOnlyList<string>? labels) =>
        (labels ?? []).Where(l => l.StartsWith(ReleasePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(l => l[ReleasePrefix.Length..].Trim()).FirstOrDefault(n => n.Length > 0);

    /// <summary>
    /// Maps an item to its seven dots (Start, Qualify, Implement, Merge, Verify dev, Verify prod, Done).
    /// Each dot is <c>done</c>, <c>pending</c>, <c>current</c>, <c>problem</c> or <c>paused</c> (Implement only, when a
    /// usage limit stopped the last run; no human step is due).
    /// <para>
    /// Label convention (compared without regard to case), because the tracker has no fields for these steps:
    /// <c>release:&lt;name&gt;</c> names the release the item ships in; <c>verified:dev</c> says a person checked it on
    /// the dev environment; <c>verified:prod</c> says a person checked it in production. <c>verified:prod</c>
    /// implies <c>verified:dev</c>, and either implies the item was merged.
    /// </para>
    /// <para>
    /// Rules: Start is done once the item has a triage, a run, a pool entry or a running job, otherwise current.
    /// Qualify is done for agent-ready (or an item that already ran), problem for needs-human, otherwise pending.
    /// Implement is current while a job runs or the item waits to be implemented, problem when the pool parked the item,
    /// the person rejected it or the last run ended without a draft (current instead when the item is back in the pool,
    /// which will run it again), done once a run produced a draft. A needs-human question is the problem of Qualify, and
    /// Implement then stays pending. Merge is current only while a draft waits for a person: the last run's outcome is in
    /// <see cref="DraftOutcomes"/>, the gate passed, the draft files exist and the item is not parked. It is
    /// problem when the person rejected it, done when merged, when the tracker state is closed, or when a
    /// verified label exists. Verify dev is current once merged and not yet labelled <c>verified:dev</c>; Verify prod
    /// follows the same way after <c>verified:dev</c>. Done is done when the tracker state is closed
    /// (done, closed, resolved, completed) or <c>verified:prod</c> is set.
    /// </para>
    /// <para>An item with no run and no triage is outside autopilot; see <see cref="IsOutsideAutopilot"/>.</para>
    /// </summary>
    public static IReadOnlyList<PipelineDot> Dots(PipelineInput i)
    {
        var labels = i.Labels ?? [];
        // A run that ended as "not ready" or "not found" made no draft (the agent could not run, or the item has no triage).
        var hasRun = i.HasRun && !string.Equals(i.RunOutcome, "notready", StringComparison.OrdinalIgnoreCase) && !string.Equals(i.RunOutcome, "notfound", StringComparison.OrdinalIgnoreCase);
        bool Has(string l) => labels.Any(x => string.Equals(x.Trim(), l, StringComparison.OrdinalIgnoreCase));
        var prod = Has(VerifiedProd);
        var dev = Has(VerifiedDev) || prod;
        var closed = i.TrackerState is { } s && new[] { "done", "closed", "resolved", "completed" }.Contains(s.Trim(), StringComparer.OrdinalIgnoreCase);
        var ready = string.Equals(i.TriageLabel, "agent-ready", StringComparison.OrdinalIgnoreCase);
        var needsHuman = string.Equals(i.TriageLabel, "needs-human", StringComparison.OrdinalIgnoreCase);
        var merged = string.Equals(i.HumanDecision, "merged", StringComparison.OrdinalIgnoreCase) || closed || dev;
        var rejectedByPerson = string.Equals(i.HumanDecision, "rejected", StringComparison.OrdinalIgnoreCase) && !merged;
        var gateRejected = string.Equals(i.GateVerdict, "rejected", StringComparison.OrdinalIgnoreCase);
        // A run a usage limit stopped is neither a failure nor a draft: the task waits to run again.
        var paused = i.StoppedByUsageLimit && !merged;
        var parked = i.Parked is not null && !merged;
        var published = DraftOutcomes.Contains(i.RunOutcome);
        var gatePassed = string.Equals(i.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase);
        var draft = i.HasRun && published && gatePassed && !i.DraftFilesMissing && !paused && !parked && !merged && !rejectedByPerson;
        // The last run ended and left nothing to review.
        var noDraft = i.HasRun && (!published || gateRejected || i.DraftFilesMissing) && !paused && !merged;

        var started = !string.IsNullOrEmpty(i.TriageLabel) || i.HasRun || i.InPool || i.JobActive || parked || merged;
        var start = started ? DotState.Done : DotState.Current;
        var qualify = needsHuman && !hasRun && !merged ? DotState.Problem
            : ready || hasRun || merged ? DotState.Done
            : started ? DotState.Current : DotState.Pending;

        string implement;
        if (merged) implement = DotState.Done;
        else if (i.JobActive) implement = DotState.Current;
        else if (qualify == DotState.Problem) implement = DotState.Pending;
        else if (parked || rejectedByPerson) implement = DotState.Problem;
        else if (paused) implement = DotState.Paused;
        // A task back in the pool is run again by the pool, so nobody has to act on the old run.
        else if (noDraft) implement = i.InPool ? DotState.Current : DotState.Problem;
        else if (hasRun) implement = DotState.Done;
        else if (ready) implement = DotState.Current;
        else implement = DotState.Pending;

        var merge = merged ? DotState.Done : rejectedByPerson ? DotState.Problem : draft ? DotState.Current : DotState.Pending;
        var verifyDev = dev ? DotState.Done : merged ? DotState.Current : DotState.Pending;
        var verifyProd = prod ? DotState.Done : dev ? DotState.Current : DotState.Pending;
        var done = closed || prod ? DotState.Done : DotState.Pending;

        string[] states = [start, qualify, implement, merge, verifyDev, verifyProd, done];
        return Steps.Select((step, n) => new PipelineDot(step, states[n])).ToList();
    }

    /// <summary>A human step is due when a person must answer, decide, retry or verify: any problem dot, or a current Merge or Verify dot.</summary>
    public static (bool Due, string? Label) ActionDue(IReadOnlyList<PipelineDot> dots)
    {
        string StateOf(string step) => dots.First(d => d.Step == step).State;
        if (StateOf("Qualify") == DotState.Problem) return (true, "Answer");
        if (StateOf("Implement") == DotState.Problem || StateOf("Merge") == DotState.Problem) return (true, "Review");
        if (StateOf("Merge") == DotState.Current) return (true, "Review draft");
        if (StateOf("Verify dev") == DotState.Current) return (true, "Verify dev");
        if (StateOf("Verify prod") == DotState.Current) return (true, "Verify prod");
        return (false, null);
    }

    /// <summary>
    /// The action of a card: <see cref="ActionDue"/>, with the true problem named. A parked task gives the park reason
    /// and what unparks it; a person is due only when <see cref="PoolWaiting"/> says the park waits for a person (not for
    /// another task or the pool, #523), the same rule as the Inbox. A parked task that also has a triage question keeps
    /// its problem on Qualify and stays due: the question waits for a person. A run without a draft says how it ended.
    /// </summary>
    public static (bool Due, string? Label, string? Short, string? Hint) ActionOf(PipelineInput i, IReadOnlyList<PipelineDot> dots)
    {
        var (due, label) = ActionDue(dots);
        string StateOf(string step) => dots.First(d => d.Step == step).State;
        // A merged item is past its park, and a running job is what happens to it now.
        if (i.Parked is { } parked && StateOf("Merge") != DotState.Done && !i.JobActive)
        {
            var wait = PoolWaiting.Classify(parked.WorkItemId, "parked", parked, null, null, false);
            var (why, unpark) = ParkedText(wait);
            return StateOf("Qualify") == DotState.Problem
                ? (true, why, "Answer", "Answer its question, then it can run again.")
                : (wait.Group == PoolWaitGroup.You, why, "Parked", unpark);
        }

        var implementProblem = StateOf("Implement") == DotState.Problem;
        var rejectedByPerson = string.Equals(i.HumanDecision, "rejected", StringComparison.OrdinalIgnoreCase);
        return implementProblem && !rejectedByPerson
            ? (due, ProblemText(i), "Review", null)
            : (due, label, null, null);
    }

    private static (string Why, string Unpark) ParkedText(PoolWaitReason wait)
    {
        if (wait is { Group: PoolWaitGroup.OtherTask, WaitsFor: { } other })
        {
            return ($"Parked: waits for #{other}", $"It can run again when #{other} is merged: Autopilot mode then puts it back, otherwise unpark it.");
        }

        var why = wait.Text.StartsWith("parked: ", StringComparison.Ordinal) ? wait.Text["parked: ".Length..] : wait.Text;
        var unpark = wait.Group == PoolWaitGroup.Pool
            ? "Unpark it or run the pool again when the cause is gone."
            : "Fix the cause, then unpark it (Retry in the Inbox).";
        return ($"Parked: {why.TrimEnd('.')}", unpark);
    }

    private const int ProblemLength = 60;

    /// <summary>What is wrong with a last run that left no draft, in a few words.</summary>
    private static string ProblemText(PipelineInput i)
    {
        if (string.Equals(i.GateVerdict, "rejected", StringComparison.OrdinalIgnoreCase)) return "Rejected by the gate";
        if (DraftOutcomes.Contains(i.RunOutcome)) return "Draft files are missing";

        var message = i.RunMessage?.Trim().Split('\n')[0].Trim() ?? "";
        if (SliceStopped.Match(message) is { Success: true } slice)
        {
            var what = new[] { "test command", "build command", "implementer run failed", "made no changes" }
                .FirstOrDefault(w => message.Contains(w, StringComparison.OrdinalIgnoreCase));
            return $"Failed at slice {slice.Groups[1].Value}" + (what is null ? "" : $": {what}");
        }

        var outcome = i.RunOutcome?.Trim().ToLowerInvariant() ?? "";
        var head = outcome switch
        {
            "rejected" => "Rejected",
            "failed" => "Failed",
            "notready" => "Not ready",
            "notfound" => "Task not found",
            "cancelled" => "Run cancelled",
            "nochange" => "No changes made",
            "" => "Run ended without a draft",
            _ => $"Run ended: {outcome}",
        };
        if (outcome is not ("rejected" or "failed") || message.Length == 0) return head;
        if (message.Contains("made no changes", StringComparison.OrdinalIgnoreCase)) return "No changes made";
        return $"{head}: {(message.Length <= ProblemLength ? message.TrimEnd('.') : message[..(ProblemLength - 1)].TrimEnd() + "…")}";
    }

    // The start of the reason AutopilotPipeline gives when a slice plan stops.
    private static readonly Regex SliceStopped = new(@"^The slice plan stopped at slice (\d+) of \d+", RegexOptions.CultureInvariant);
}
