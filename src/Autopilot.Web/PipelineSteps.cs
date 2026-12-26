using Autopilot.Core.Pipeline;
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

    /// <summary>Stopped by a usage limit or a gate timeout (the machine, not the task): shown in the amber pause style, not as a problem.</summary>
    public const string Paused = "paused";

    /// <summary>A step of a closed task that did not run and never will: drawn with the skip style, never as waiting.</summary>
    public const string Skipped = "skipped";

    /// <summary>Its run was stopped or died before it ended: a neutral ring, neither running nor failed.</summary>
    public const string Stopped = "stopped";

    /// <summary>A sub-step only, never a dot: it waits for a person, drawn as an amber ring ("PR review" until the merge).</summary>
    public const string Waiting = "waiting";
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
    string? ParkReason = null,
    string? MergedInto = null,
    string? RunMessage = null,
    bool HasHistory = false,
    bool SpecApplies = true,
    bool Released = false,
    bool IsGroup = false);

/// <summary>Tones of the status line under the steps: the colour rule is red = failure, hold = waits for a person (amber), ok = merged or done.</summary>
public static class StatusTone
{
    public const string Ok = "ok";
    public const string Wait = "wait";
    public const string Bad = "bad";
    public const string Idle = "idle";
}

/// <summary>
/// What a row says under its steps: the text, its tone (<see cref="StatusTone"/>) and, when the current step has a name
/// of its own, that name ("Merged", "Review draft", "Gate failed"). Derived from the stored run and pool events.
/// </summary>
public sealed record PipelineStatus(string Text, string Tone, string? Pill = null);

/// <summary>
/// One dot: the step name, its state and its id (from <see cref="PipelineDisplaySteps"/>; the scripts compare by id).
/// <paramref name="Hidden"/> marks a step the project's pipeline does not run (#488): the card sends every dot, but a list draws only the others.
/// </summary>
public sealed record PipelineDot(string Step, string State, string Id, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Hidden = false);

/// <summary>One step of the registry as the scripts read it.</summary>
public sealed record PipelineStepInfo(string Id, string Name, IReadOnlyList<PipelineStepInfo> SubSteps);

/// <summary>The registry the scripts read: the steps in order and the old names that read as a step id.</summary>
public sealed record PipelineStepRegistry(IReadOnlyList<PipelineStepInfo> Steps, IReadOnlyDictionary<string, string> Aliases);

/// <summary>What the Pipeline card needs: the dots, the outside-autopilot flag, the release and the action-due flag.</summary>
public sealed record PipelineCard(IReadOnlyList<PipelineDot> Dots, bool OutsideAutopilot, string? Release, bool ActionDue, string? ActionLabel, IReadOnlyList<string> Labels, IReadOnlyList<PipelineStage>? Stages = null, PipelineDetail? Detail = null, bool HasSystemDiff = false, bool ByPool = false, string? Cost = null, PipelineStatus? Status = null, IReadOnlyList<string>? VisibleSteps = null);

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
/// it started while it runs (the page counts the time from there). <paramref name="Seconds"/> is the length of a finished
/// step in seconds, for the total of the collapsed Build line.
/// </summary>
/// <param name="Note">A short reason in plain words for a chip that did not pass on its merits, for example "gate timed out, not judged" or "fixed after review".</param>
/// <param name="Hint">A longer explanation of the note, shown in the chip's title.</param>
/// <param name="By">Who did it, for the chip's badge (ADR 0158): a model family ("opus"), "code" or "human"; null when the stored run does not say.</param>
/// <param name="Group">The review round a Build chip is grouped under, set only when the review ran more than once.</param>
/// <param name="Verdict">What a review round found: "Approved" or "Changes asked".</param>
/// <param name="Rules">The rules of docs/GATE.md a check of the Gate covers, for its hover text.</param>
/// <param name="Attempt">For a Build or Approve chip: the number of the attempt it belongs to, counted 1, 2... in the order the task's
/// pipeline runs happened (a new pool run, or a new attempt within one). Null for the chips of other stages.</param>
/// <param name="Round">For a Build chip: the review round it belongs to (1, 2...). The names carry no number; the page groups by this field.</param>
/// <param name="Model">The model the chip's own agent run recorded (#495), such as "claude-opus-5-5"; null for a step with no agent or a run that recorded none.</param>
/// <param name="Label">The text the page shows instead of <paramref name="Name"/> when it says more than the name (#495): "Round 1: changes asked, 2 findings",
/// "Fix round 1". The name stays the key the steps are matched by.</param>
/// <param name="Href">A link the chip opens (#495): the draft pull request of the Merge step.</param>
public sealed record PipelineSubStep(string Name, string State, string? Time = null, DateTimeOffset? Since = null, int? Seconds = null, string? Note = null, string? Hint = null, int? Attempt = null, int? Round = null,
    string? Model = null, string? Label = null, string? Href = null, string? By = null, int? Group = null, string? Verdict = null, string? Rules = null,
    long? RunId = null, IReadOnlyList<McpBadge>? Mcp = null);

/// <summary>
/// The icon of a project MCP server that a step called (ADR 0283). <see cref="Text"/> is the tooltip and the screen-reader text: the title,
/// the allowed calls, the denied calls and the tool names; never arguments or answers. <see cref="IconUrl"/> is null for the letter badge.
/// </summary>
public sealed record McpBadge(string Server, string Title, string Letter, string? IconUrl, int Calls, int Denied, IReadOnlyList<string> Tools, string Text);

/// <summary>One stage node of the detail stepper: its state follows the dot (null in a live overlay: keep the dot), plus its sub-steps.</summary>
public sealed record PipelineStage(string Step, string? State, IReadOnlyList<PipelineSubStep> SubSteps, string Id = "")
{
    /// <summary>Who did the step when it has no sub-step of its own (Triage): the family of the model its run stored, or null (ADR 0167).</summary>
    public string? By { get; init; }

    /// <summary>The model the step's run recorded, for the badge's hover text; null when it recorded none.</summary>
    public string? Model { get; init; }

    /// <summary>True when the latest triage run failed to run: the step is red, not the amber wait for an answer (#504).</summary>
    public bool RunFailed { get; init; }

    /// <summary>The project MCP servers the step or one of its sub-steps called, summed (ADR 0283); null when none.</summary>
    public IReadOnlyList<McpBadge>? Mcp { get; init; }
}

public static class PipelineSteps
{
    /// <summary>
    /// Maps the dots to the stage list of the detail stepper. A stage keeps its dot state; its chips are our own
    /// pipeline's steps, pending here (Verify's two chips follow the verified labels). The panel loads the live chips of
    /// the selected task (<see cref="PipelineLiveSteps"/>).
    /// </summary>
    public static IReadOnlyList<PipelineStage> Stages(IReadOnlyList<PipelineDot> dots, IReadOnlyList<string>? labels = null, PipelineShape? shape = null, IReadOnlyList<string>? visible = null, bool byPool = false)
    {
        shape ??= PipelineShape.Legacy;
        return PipelineDisplaySteps.All.Where(step => visible is null || visible.Contains(step.Id)).Select(step =>
        {
            var state = dots.FirstOrDefault(d => d.Id == step.Id)?.State ?? DotState.Pending;
            var chips = step.Id == PipelineDisplaySteps.Verify
                ? PipelineLiveSteps.VerifyChips(labels, state == DotState.Current, shape)
                : PipelineLiveSteps.DefaultsOf(step.Id, shape, byPool)
                    .Select(n => PipelineLiveSteps.Planned(n, DotState.Pending)).ToList();
            IReadOnlyList<PipelineSubStep> shown = state == DotState.Skipped ? [.. chips.Select(c => c with { State = DotState.Skipped })]
                : step.Id == PipelineDisplaySteps.Merge ? [.. chips.Select(c => PersonReview(c, state))] : chips;
            return new PipelineStage(step.Name, state, shown, step.Id);
        }).ToList();
    }

    /// <summary>
    /// Lays the card's dots over live stages: a stage whose dot is done has nothing left to wait for, so its pending chips show as done
    /// (an old task has no stored step for them, such as a draft merged by hand or a project that kept no agent runs). The PR review
    /// follows the Merge dot: it waits for a person while a draft does, and it fails when a person rejected the draft.
    /// </summary>
    public static IReadOnlyList<PipelineStage> WithDots(IReadOnlyList<PipelineStage> stages, IReadOnlyList<PipelineDot> dots)
    {
        // A step the live chips show as failed ends the run: the steps after it did not run, whatever the card's dots say. A run
        // the harness rejected at Green test has a rejected gate verdict, so its Build dot is done and its Gate dot is red.
        var failedAt = stages.ToList().FindIndex(s => s.State == DotState.Problem);
        return [.. stages.Select((s, at) =>
        {
            if (failedAt >= 0 && at == failedAt) return s;
            if (failedAt >= 0 && at > failedAt) return s.SubSteps.All(c => c.State is DotState.Pending or PipelineLiveSteps.Off) ? s with { State = DotState.Pending } : s;
            return dots.FirstOrDefault(d => d.Id == s.Id)?.State switch
            {
                DotState.Done when s.SubSteps.Any(c => c.State is DotState.Pending or DotState.Waiting) =>
                    s with { State = s.State == DotState.Current && !s.SubSteps.Any(c => c.State == DotState.Current) ? DotState.Done : s.State, SubSteps = [.. s.SubSteps.Select(c => c.State is DotState.Pending or DotState.Waiting ? c with { State = DotState.Done } : c)] },
                { } state when s.Id == PipelineDisplaySteps.Merge => s with { SubSteps = [.. s.SubSteps.Select(c => PersonReview(c, state))] },
                _ => s,
            };
        })];
    }

    private static PipelineSubStep PersonReview(PipelineSubStep chip, string merge) =>
        chip.Name != PipelineLiveSteps.PrReview || chip.State is not (DotState.Pending or DotState.Waiting) ? chip
        : merge == DotState.Current ? chip with { State = DotState.Waiting }
        : merge == DotState.Problem ? chip with { State = DotState.Problem }
        : merge == DotState.Done ? chip with { State = DotState.Done }
        : chip;

    /// <summary>
    /// The dots of a task that runs now, following the live stages of its panel (#488): a step the run has moved past is done and
    /// the one it works on is current. The card's own dot knows only that the task runs, so it keeps Build current to the end.
    /// </summary>
    public static IReadOnlyList<PipelineDot> FollowRun(IReadOnlyList<PipelineDot> dots, IReadOnlyList<PipelineStage> live) =>
        [.. dots.Select(d => live.FirstOrDefault(s => s.Id == d.Id)?.State is { } state && state is DotState.Done or DotState.Current ? d with { State = state } : d)];

    /// <summary>The step names in order, read from the Core registry (<see cref="PipelineDisplaySteps"/>).</summary>
    public static readonly string[] Steps = [.. PipelineDisplaySteps.All.Select(s => s.Name)];

    /// <summary>What <c>GET /api/pipeline/steps</c> returns: the Core registry and its aliases, for the scripts that keep no copy.</summary>
    public static PipelineStepRegistry Registry() => new(
        PipelineDisplaySteps.All.Select(s => new PipelineStepInfo(s.Id, s.Name, s.SubSteps.Select(x => new PipelineStepInfo(x.Id, x.Name, [])).ToList())).ToList(),
        new Dictionary<string, string>(PipelineDisplaySteps.Aliases));

    /// <summary>
    /// The meta line of a task that runs now (#535): the "last activity" of the run before it is not the task's activity any more, so it reads
    /// "running since" the slot's start, or is left out when no slot says.
    /// </summary>
    public static PipelineDetail? WhileRunning(PipelineDetail? detail, Autopilot.Core.Pool.PoolSlot? slot) => detail is null ? null
        : detail with
        {
            Meta = [.. detail.Meta.Where(m => !m.Text.StartsWith("last activity ", StringComparison.Ordinal))
                .Concat(slot is null ? [] : [new PipelineMetaPart($"running since {slot.Since.UtcDateTime:yyyy-MM-dd HH:mm} UTC")])],
        };

    public const string ReleasePrefix = "release:";
    public const string VerifiedDev = "verified:dev";
    public const string VerifiedProd = "verified:prod";

    /// <summary>The card of one list entry; <paramref name="jobActive"/> says whether an implement job is running for it.</summary>
    /// <param name="budget">Task 748: how much of its budget the task used ("3 of 8 runs, 5 of 24 hours"); shown in the meta line when given.</param>
    public static PipelineCard CardOf(WorkItemListEntry item, bool jobActive, int eventCount = 0, bool hasSystemDiff = false, bool byPool = false, decimal? costUsd = null, string? parkReason = null, string? mergedInto = null, string? budget = null, PipelineShape? shape = null, bool hasHistory = false, bool specApplies = true, bool released = false, bool isGroup = false, TaskRunView? taskRun = null)
    {
        shape ??= PipelineShape.Legacy;
        var run = item.LastRun;
        var input = new PipelineInput(
            item.State, item.Labels, item.Triage?.Label, run is not null, run?.Outcome, run?.GateVerdict,
            run?.HumanDecision?.ToString().ToLowerInvariant(), jobActive, item.InPool, run?.StoppedByUsageLimit == true,
            parkReason, mergedInto, run?.Message, hasHistory, specApplies, released, isGroup);
        var dots = Dots(input, shape);
        // ADR 0202: the run model gives the dots while the task's current run is at a step, stopped or failed.
        var fromRun = WithRun(dots, taskRun);
        var runDriven = !ReferenceEquals(fromRun, dots);
        dots = fromRun;
        var visible = shape.VisibleSteps(specApplies);
        var (due, label) = ActionDue(dots, item.Labels);
        if (runDriven && taskRun is { InFlight: true, Live: true }) (due, label) = (false, null);
        if (!shape.DraftPr && label == ReviewDraft) label = ReviewPr;
        // A step the pipeline does not run is marked, not removed: a client that reads only the dots (an open page of an older build) still draws the panel's steps.
        dots = [.. dots.Select(d => visible.Contains(d.Id) ? d : d with { Hidden = true })];
        return new PipelineCard(dots, IsOutsideAutopilot(input), ReleaseOf(item.Labels), due, label, item.Labels ?? [], PipelineLiveSteps.Worded(Stages(dots, item.Labels, shape, visible, byPool || item.InPool), shape.DraftPr), DetailOf(item, eventCount, budget, shape.DraftPr), hasSystemDiff && run is not null, byPool || item.InPool, costUsd is { } cost ? PipelineRunView.FormatCost(cost) : null, Plain(runDriven ? StatusOfRun(taskRun!) : StatusOf(input, dots), shape.DraftPr), visible);
    }

    /// <summary>
    /// The dots of a task whose current run is at a step of the pool, stopped or failed (ADR 0202): the steps before the run's step are
    /// done, the step is current (the pool works on it), stopped (the worker is gone) or a problem (the attempt failed), the rest pending.
    /// A run that ended its attempt another way (done, parked, needs a person, built) leaves the dots as they are: its merge, verify and
    /// release facts are set by people on the tracker after the run, not run state. A task with no run row (all its work was done before the
    /// run model) keeps the dots derived from the last run, labels and branches: that is the fallback of ADR 0202 (kept, with a test). Returns the same list when nothing changes.
    /// </summary>
    public static IReadOnlyList<PipelineDot> WithRun(IReadOnlyList<PipelineDot> dots, TaskRunView? run)
    {
        if (run is null || dots.All(d => d.State == DotState.Skipped)) return dots;
        if (!run.InFlight && run.Stored is not (RunState.Stopped or RunState.Failed)) return dots;
        var at = IndexOf(StepIdOf(run.Step));
        var state = run.Stored == RunState.Failed ? DotState.Problem : run.Shown == RunState.Stopped ? DotState.Stopped : DotState.Current;
        return [.. PipelineDisplaySteps.All.Select((s, i) => new PipelineDot(s.Name, i < at ? DotState.Done
            : i == at ? state
            // Spec has no run of its own: it is passed once Build is reached.
            : DotState.Pending, s.Id))];
    }

    private static int IndexOf(string id) => PipelineDisplaySteps.All.Select((s, i) => (s.Id, i)).First(x => x.Id == id).i;

    /// <summary>The display step a run state belongs to.</summary>
    private static string StepIdOf(RunState step) => step switch
    {
        RunState.Created or RunState.Triaging => PipelineDisplaySteps.Intake,
        RunState.Approving => PipelineDisplaySteps.Approve,
        RunState.WaitingToMerge or RunState.Merging => PipelineDisplaySteps.Merge,
        _ => PipelineDisplaySteps.Build,
    };

    /// <summary>The line under the steps of a task driven by its run: a live run says nothing (the dots and chips say it), a stopped or failed one says why.</summary>
    private static PipelineStatus? StatusOfRun(TaskRunView run) => run.Shown switch
    {
        RunState.Stopped => new PipelineStatus(run.Reason is { Length: > 0 } r ? $"Stopped: {FirstLine(r)}" : "Stopped", StatusTone.Idle),
        RunState.Failed => new PipelineStatus(run.Reason is { Length: > 0 } r ? $"Failed: {FirstLine(r)}" : "Failed", StatusTone.Bad),
        _ => null,
    };

    /// <summary>
    /// Lays a stopped run over the stages of the panel: the stage of a stopped dot is stopped, and a chip that still says it runs
    /// (its worker is gone) is stopped too.
    /// </summary>
    public static IReadOnlyList<PipelineStage> WithStoppedDots(IReadOnlyList<PipelineStage> stages, IReadOnlyList<PipelineDot> dots) =>
        [.. stages.Select(s => dots.FirstOrDefault(d => d.Id == s.Id)?.State == DotState.Stopped
            ? s with { State = DotState.Stopped, SubSteps = [.. s.SubSteps.Select(c => c.State == DotState.Current ? c with { State = DotState.Stopped, Since = null } : c)] }
            : s)];

    /// <summary>The words for a person's review of a pull request that is not a draft (<c>publisher.draft</c> false): "PR waits for you", "Review PR".</summary>
    private static PipelineStatus? Plain(PipelineStatus? status, bool draft) => draft || status is null ? status
        : status with { Text = status.Text == DraftWaits ? PlainWaits : status.Text, Pill = status.Pill == ReviewDraft ? ReviewPr : status.Pill };

    /// <summary>The stored run message says "A draft is waiting for a person" whatever <c>publisher.draft</c> is; with false it says "A PR".</summary>
    private static string? PlainMessage(string? message, bool draft) => draft || message is null ? message : message.Replace("A draft is waiting", "A PR is waiting", StringComparison.Ordinal);

    private const string DraftWaits = "Draft waits for you";
    private const string PlainWaits = "PR waits for you";
    public const string ReviewDraft = "Review draft";
    public const string ReviewPr = "Review PR";

    /// <summary>
    /// The meta line, Result and Note from data the app has. A field with no data is left out. The tracker name and a
    /// pull request link are not in the list data, so the link is the task's own URL.
    /// </summary>
    public static PipelineDetail DetailOf(WorkItemListEntry item, int eventCount, string? budget = null, bool draft = true)
    {
        var run = item.LastRun;
        var meta = new List<PipelineMetaPart>();
        if (!string.IsNullOrWhiteSpace(item.State)) meta.Add(new PipelineMetaPart(item.State!));
        if (!string.IsNullOrWhiteSpace(item.AssignedTo)) meta.Add(new PipelineMetaPart(item.AssignedTo!));
        if (!string.IsNullOrWhiteSpace(item.Url)) meta.Add(new PipelineMetaPart("Open task", item.Url));
        if (eventCount > 0) meta.Add(new PipelineMetaPart($"{eventCount} event{(eventCount == 1 ? "" : "s")}"));
        if (run is not null)
        {
            // A person's decision, the merge included, is activity too: it comes after the run ended.
            var last = run.HumanDecidedAt is { } decided && decided > run.FinishedAt ? decided : run.FinishedAt;
            meta.Add(new PipelineMetaPart($"last activity {last.UtcDateTime:yyyy-MM-dd HH:mm} UTC"));
        }
        if (!string.IsNullOrWhiteSpace(budget)) meta.Add(new PipelineMetaPart($"budget {budget}"));

        var result = run is null ? "" : string.Join(" · ", new[]
        {
            run.OutcomeText,
            string.IsNullOrEmpty(run.GateVerdict) ? null : $"gate {run.GateVerdict}",
            run.DecisionText is { } d ? $"person {d}" : null,
        }.Where(x => !string.IsNullOrEmpty(x)));
        var note = !string.IsNullOrWhiteSpace(item.Triage?.Reason) ? item.Triage!.Reason
            : run is { StoppedByUsageLimit: true } ? run.OutcomeText : PlainMessage(run?.Message, draft) ?? "";
        return new PipelineDetail(meta, result.Length > 0 ? result : "–", string.IsNullOrWhiteSpace(note) ? "–" : note, LogOf(item, draft));
    }

    static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") + " UTC";

    /// <summary>
    /// The log by stage, built only from the last run: Build holds the run outcome, Gate the gate verdict, Merge
    /// holds the person's decision. A group with no lines is left out; no run gives an empty log.
    /// </summary>
    public static IReadOnlyList<PipelineLogGroup> LogOf(WorkItemListEntry item, bool draft = true)
    {
        var run = item.LastRun;
        if (run is null) return [];
        var groups = new List<PipelineLogGroup>();
        var build = PipelineDisplaySteps.NameOf(PipelineDisplaySteps.Build)!;

        var implement = new List<PipelineLogLine>();
        if (!string.IsNullOrWhiteSpace(run.Outcome))
            implement.Add(run.StoppedByUsageLimit
                ? new PipelineLogLine(Stamp(run.StartedAt), "agent", build, DotState.Paused, run.OutcomeText)
                : new PipelineLogLine(Stamp(run.StartedAt), "agent", build, run.Outcome,
                    string.IsNullOrWhiteSpace(run.Message) ? null : PlainMessage(run.Message, draft)));
        if (implement.Count > 0) groups.Add(new PipelineLogGroup(build, Stamp(run.StartedAt), Stamp(run.FinishedAt), implement));

        if (!string.IsNullOrWhiteSpace(run.GateVerdict))
            groups.Add(new PipelineLogGroup(PipelineDisplaySteps.NameOf(PipelineDisplaySteps.Approve)!, Stamp(run.FinishedAt), Stamp(run.FinishedAt),
                [new PipelineLogLine(Stamp(run.FinishedAt), "gate", "Gate", run.GateVerdict, null)]));

        if (run.HumanDecision is { } d)
        {
            var at = run.HumanDecidedAt is { } t ? Stamp(t) : null;
            groups.Add(new PipelineLogGroup(PipelineDisplaySteps.NameOf(PipelineDisplaySteps.Merge)!, at, at,
                [new PipelineLogLine(at, "person", "Decision", d.ToString().ToLowerInvariant(), run.DecisionSource is { } src ? DecisionSources.Phrase(src) : null)]));
        }
        return groups;
    }

    /// <summary>
    /// An item that never went through the tool: no run and no triage. A job that is running or a pool entry
    /// also counts as going through the tool.
    /// </summary>
    public static bool IsOutsideAutopilot(PipelineInput i) =>
        !i.HasRun && string.IsNullOrEmpty(i.TriageLabel) && !i.JobActive && !i.InPool && !i.HasHistory;

    /// <summary>The release of an item: the name in its <c>release:&lt;name&gt;</c> label, or null.</summary>
    public static string? ReleaseOf(IReadOnlyList<string>? labels) =>
        (labels ?? []).Where(l => l.StartsWith(ReleasePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(l => l[ReleasePrefix.Length..].Trim()).FirstOrDefault(n => n.Length > 0);

    /// <summary>
    /// Maps an item to its dots, one per step of <see cref="PipelineDisplaySteps"/> (Triage (id <c>intake</c>), Spec, Build, Gate (id <c>approve</c>),
    /// Merge, Verify, Done). Each dot is <c>done</c> (passed), <c>pending</c> (waiting), <c>current</c>
    /// (running, or needs a person when a person must act), <c>problem</c> (failed) or <c>paused</c> (Build only, when a
    /// usage limit stopped the last run; no human step is due).
    /// <para>
    /// Label convention (compared without regard to case), because the tracker has no fields for these steps:
    /// <c>release:&lt;name&gt;</c> names the release the item ships in; <c>verified:dev</c> says a person checked it on
    /// the dev environment; <c>verified:prod</c> says a person checked it in production. <c>verified:prod</c>
    /// implies <c>verified:dev</c>, and either implies the item was merged.
    /// </para>
    /// <para>
    /// Rules: Intake is current until the item has a triage, a run, a pool entry or a running job; then it is done for
    /// agent-ready (or an item that already ran), a problem for needs-human, otherwise still current.
    /// Spec is done once Build has started (a run, a running job or merged). Build is current while a job runs or the
    /// item waits to be built, problem when the run failed or the harness stopped it, done once a run produced a draft.
    /// Gate is done once a draft exists or the item is merged; a gate rejection makes it a problem.
    /// Merge is current while a draft waits for a person, problem when the person rejected it, done when merged, when
    /// the tracker state is finished and Autopilot worked on the item, or when a verified label exists. Verify is current
    /// once merged into main (not only into the pool branch) or after <c>verified:dev</c>, done with <c>verified:prod</c>.
    /// Done is done when the tracker state is finished (<see cref="TrackerDoneStates.BuiltIn"/>) or <c>verified:prod</c> is set, and,
    /// in a project that verifies no environment, once the work is merged (not only into the pool branch).
    /// </para>
    /// <para>
    /// A finished tracker state alone proves no step of ours (ADR 0078). An item in such a state that Autopilot never
    /// worked on (no run, no stored step, no pool entry, no running job, no merge, no verified label) counts as not merged.
    /// A finished item with no known merge has every dot <c>skipped</c>, Done too (status "Closed"), whatever its history shows.
    /// With a <see cref="PipelineShape"/> that verifies no environment, Verify is never current and Done does not wait for it.
    /// </para>
    /// <para>An item with no run and no triage is outside autopilot; see <see cref="IsOutsideAutopilot"/>.</para>
    /// </summary>
    public static IReadOnlyList<PipelineDot> Dots(PipelineInput i, PipelineShape? shape = null)
    {
        shape ??= PipelineShape.Legacy;
        var labels = i.Labels ?? [];
        // A run that ended as "not ready" or "not found" made no draft (the agent could not run, or the item has no triage).
        var hasRun = i.HasRun && !RunOutcomes.Is(i.RunOutcome, RunOutcomes.NotReady) && !RunOutcomes.Is(i.RunOutcome, RunOutcomes.NotFound);
        bool Has(string l) => labels.Any(x => string.Equals(x.Trim(), l, StringComparison.OrdinalIgnoreCase));
        var prod = Has(VerifiedProd);
        var dev = Has(VerifiedDev) || prod;
        // Verified means every environment the project checks: prod when prod is checked, else dev. A project that checks none has nothing to verify.
        var verified = shape.HasVerify && (shape.Prod ? prod : dev);
        var closed = TrackerDoneStates.IsDone(i.TrackerState);
        var ready = string.Equals(i.TriageLabel, "agent-ready", StringComparison.OrdinalIgnoreCase);
        var needsHuman = string.Equals(i.TriageLabel, "needs-human", StringComparison.OrdinalIgnoreCase);
        // The pool merged the task into its branch (the event "Merged into <branch> as <sha>"): it is Merged, whatever the last run says.
        // A finished tracker state alone proves no step of ours (ADR 0078): it counts as merged only for an item Autopilot worked on.
        // A closed task is merged when a person or the pool merged it, or when its run published a draft that passed the gate and the
        // task was then closed (the pull request was merged by hand). A closed task whose work never reached a draft was closed without a merge.
        var draftMade = hasRun && RunOutcomes.MadeDraft(i.RunOutcome, i.GateVerdict);
        var merged = string.Equals(i.HumanDecision, "merged", StringComparison.OrdinalIgnoreCase) || dev || !string.IsNullOrEmpty(i.MergedInto)
            || (closed && i.Released)
            || (closed && draftMade && !string.Equals(i.HumanDecision, "rejected", StringComparison.OrdinalIgnoreCase));
        // Closed with no known merge: no step is claimed, Done included, and none waits (a step that did not prove itself is skipped).
        if (closed && !merged)
        {
            return PipelineDisplaySteps.All.Select(step => new PipelineDot(step.Name, DotState.Skipped, step.Id)).ToList();
        }

        var rejectedByPerson = string.Equals(i.HumanDecision, "rejected", StringComparison.OrdinalIgnoreCase) && !merged;
        var gateRejected = string.Equals(i.GateVerdict, "rejected", StringComparison.OrdinalIgnoreCase);
        // A run a usage limit stopped is neither a failure nor a draft: the task waits to run again.
        var paused = i.StoppedByUsageLimit && !merged;
        var failed = RunOutcomes.Is(i.RunOutcome, RunOutcomes.Failed) && !paused;
        // A task the pool parked is never a draft, whatever its last run says.
        var parked = !string.IsNullOrWhiteSpace(i.ParkReason) && !merged;
        // A draft exists only when the last run really published one (outcome Published and the gate passed).
        var draft = hasRun && RunOutcomes.MadeDraft(i.RunOutcome, i.GateVerdict) && !paused && !merged && !rejectedByPerson && !parked;
        // A run that ended without a draft (the harness rejected it, it published nothing): the problem is Build,
        // or Build is current again when the pool will retry it.
        var stopped = hasRun && !draft && !RunOutcomes.MadeDraft(i.RunOutcome, i.GateVerdict) && !merged && !paused && !gateRejected && !failed && !rejectedByPerson && i.RunOutcome is not null;

        var started = !string.IsNullOrEmpty(i.TriageLabel) || hasRun || i.InPool || i.JobActive || merged;
        // The first step is Triage (id intake, ADR 0167): once the item is known, the step is in the triage's state.
        var intake = !started ? DotState.Current
            : needsHuman && !hasRun && !merged ? DotState.Problem
            : ready || hasRun || merged ? DotState.Done : DotState.Current;
        // Spec has no run of its own yet (tasks 627, 630): it passes once Build has started.
        var spec = hasRun || i.JobActive || merged ? DotState.Done : DotState.Pending;

        string build;
        if (merged) build = DotState.Done;
        else if (i.JobActive) build = DotState.Current;
        else if (failed) build = DotState.Problem;
        else if (stopped) build = i.InPool && !parked ? DotState.Current : DotState.Problem;
        else if (gateRejected || rejectedByPerson) build = DotState.Done; // the build made a draft; the gate or a person turned it down
        else if (parked) build = DotState.Pending;
        else if (paused) build = DotState.Paused;
        else if (hasRun) build = DotState.Done;
        else if (ready) build = DotState.Current;
        else build = DotState.Pending;

        // The Gate has no state of its own on the card: a draft means it passed. A gate rejection fails it.
        var drafted = merged || draft || rejectedByPerson;
        var approve = merged ? DotState.Done : gateRejected ? DotState.Problem : drafted ? DotState.Done : DotState.Pending;

        var merge = merged ? DotState.Done : rejectedByPerson ? DotState.Problem : draft ? DotState.Current : DotState.Pending;
        // The pool's merge into its branch is not a person's merge: nothing waits on Verify until the work reaches main and a person checks it.
        var poolOnly = !string.IsNullOrEmpty(i.MergedInto) && !closed && !dev && !string.Equals(i.HumanDecision, "merged", StringComparison.OrdinalIgnoreCase);
        // A project that verifies nothing has no Verify step: it stays pending, never current after the merge.
        var verify = !shape.HasVerify ? DotState.Pending : verified || (closed && merged) ? DotState.Done : dev || (merged && !poolOnly) ? DotState.Current : DotState.Pending;
        // A project that verifies nothing has nothing left after the merge.
        var done = closed || verified || (!shape.HasVerify && merged && !poolOnly) ? DotState.Done : DotState.Pending;

        var states = new Dictionary<string, string>
        {
            [PipelineDisplaySteps.Intake] = intake, [PipelineDisplaySteps.Spec] = spec,
            [PipelineDisplaySteps.Build] = build, [PipelineDisplaySteps.Approve] = approve,
            [PipelineDisplaySteps.Merge] = merge, [PipelineDisplaySteps.Verify] = verify, [PipelineDisplaySteps.Done] = done,
        };
        return PipelineDisplaySteps.All.Select(s => new PipelineDot(s.Name, states[s.Id], s.Id)).ToList();
    }

    /// <summary>
    /// The line under the steps and the name of the current step, from the stored run and pool events, not from the step
    /// name (task 623, 626). Red is a failure, amber a task that waits for a person, green merged or done. A parked task
    /// says why; a run with no draft says what went wrong instead of "Review draft".
    /// </summary>
    public static PipelineStatus? StatusOf(PipelineInput i, IReadOnlyList<PipelineDot> dots)
    {
        string StateOf(string id) => dots.First(d => d.Id == id).State;
        // Done is also filled by a merge in a project that verifies nothing: the line then still says "Merged".
        var closed = StateOf(PipelineDisplaySteps.Done) == DotState.Done && (TrackerDoneStates.IsDone(i.TrackerState)
            || (i.Labels ?? []).Any(l => l.Trim().StartsWith("verified:", StringComparison.OrdinalIgnoreCase)));
        var unmerged = StateOf(PipelineDisplaySteps.Done) == DotState.Skipped;
        var merged = StateOf(PipelineDisplaySteps.Merge) == DotState.Done;
        var message = FirstLine(i.RunMessage);
        string WithMessage(string head) => message.Length > 0 ? $"{head}: {message}" : head;

        if (unmerged)
        {
            if (i.IsGroup) return new PipelineStatus("Group, all tasks closed", StatusTone.Idle);
            var state = i.TrackerState?.Trim() ?? string.Empty;
            // A tracker's own finished state (Resolved, Removed) says more than "Closed" for an item Autopilot never worked on.
            var worked = i.HasRun || i.JobActive || i.InPool || i.HasHistory;
            return new PipelineStatus(worked || string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase)
                ? "Closed" : $"Finished outside Autopilot (state {state})", StatusTone.Idle);
        }

        if (closed) return new PipelineStatus(TrackerDoneStates.IsDone(i.TrackerState) ? "Done · merged" : "Done", StatusTone.Ok);
        if (merged) return new PipelineStatus(string.IsNullOrWhiteSpace(i.MergedInto) ? "Merged" : FirstLine(i.MergedInto).TrimEnd('.'), StatusTone.Ok, "Merged");
        if (!string.IsNullOrWhiteSpace(i.ParkReason))
            return new PipelineStatus($"Parked: {FirstLine(i.ParkReason)}",
                StateOf(PipelineDisplaySteps.Build) == DotState.Problem || StateOf(PipelineDisplaySteps.Approve) == DotState.Problem ? StatusTone.Bad : StatusTone.Idle);
        if (StateOf(PipelineDisplaySteps.Intake) == DotState.Problem) return new PipelineStatus("Waits for an answer", StatusTone.Wait);
        if (StateOf(PipelineDisplaySteps.Merge) == DotState.Problem) return new PipelineStatus("Rejected by a person", StatusTone.Bad, "Rejected");
        if (StateOf(PipelineDisplaySteps.Merge) == DotState.Current) return new PipelineStatus(DraftWaits, StatusTone.Wait, ReviewDraft);
        if (string.Equals(i.GateVerdict, "rejected", StringComparison.OrdinalIgnoreCase)) return new PipelineStatus(WithMessage("Rejected by the gate"), StatusTone.Bad, "Gate failed");
        if (RunOutcomes.Is(i.RunOutcome, RunOutcomes.Failed) && !i.StoppedByUsageLimit) return new PipelineStatus(WithMessage("Failed"), StatusTone.Bad);
        if (StateOf(PipelineDisplaySteps.Build) == DotState.Paused) return new PipelineStatus("Paused: usage limit", StatusTone.Wait);
        if (i.HasRun && !i.JobActive && i.RunOutcome is not null && RunOutcomes.Is(i.RunOutcome, RunOutcomes.Rejected))
            return new PipelineStatus(WithMessage("Rejected by the harness") + (i.InPool ? ". Will retry." : string.Empty), i.InPool ? StatusTone.Wait : StatusTone.Bad);
        return null;
    }

    private static string FirstLine(string? text)
    {
        var line = (text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return line.Length > 140 ? line[..140].TrimEnd() + "…" : line;
    }

    /// <summary>The action label of a running Verify before a person checked dev, and after.</summary>
    public const string VerifyOnDev = "Verify on dev";
    public const string VerifyInProd = "Verify in prod";

    /// <summary>
    /// A human step is due when a person must answer, decide, retry or verify: any problem dot, or a current Merge or Verify
    /// dot. A running Verify asks for dev until <c>verified:dev</c> is on the labels, then for prod.
    /// </summary>
    public static (bool Due, string? Label) ActionDue(IReadOnlyList<PipelineDot> dots, IReadOnlyList<string>? labels = null)
    {
        string StateOf(string id) => dots.First(d => d.Id == id).State;
        if (StateOf(PipelineDisplaySteps.Intake) == DotState.Problem) return (true, "Answer");
        if (new[] { PipelineDisplaySteps.Build, PipelineDisplaySteps.Approve, PipelineDisplaySteps.Merge }.Any(id => StateOf(id) == DotState.Problem)) return (true, "Review");
        if (StateOf(PipelineDisplaySteps.Merge) == DotState.Current) return (true, ReviewDraft);
        if (StateOf(PipelineDisplaySteps.Verify) == DotState.Current)
            return (true, (labels ?? []).Any(l => string.Equals(l.Trim(), VerifiedDev, StringComparison.OrdinalIgnoreCase)) ? VerifyInProd : VerifyOnDev);
        return (false, null);
    }
}
