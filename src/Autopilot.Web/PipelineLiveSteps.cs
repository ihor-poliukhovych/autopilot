using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>
/// The live sub-steps (chips) of the stepper, task 452 and D-032: built from the stored steps of the task (D-030) and
/// the stage the running pool writes on the task's slot (<see cref="PoolStages"/>). The stages stay the task's
/// lifecycle (Start to Done); only their chips depend on who ran the task.
/// </summary>
public static class PipelineLiveSteps
{
    public const string NotRunByThePool = "Not run by the pool";
    public const string WaitingToMerge = "Waiting to merge";
    public const string MergeIntoPoolBranch = "Merge into pool branch";

    /// <summary>A chip of a step the project or the executor does not run.</summary>
    public const string Off = "off";

    /// <summary>The chips of a stage before anything ran: our own pipeline's steps, in order.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> DefaultChips = new Dictionary<string, string[]>
    {
        ["Qualify"] = ["Triage"],
        ["Implement"] = ["Implementer 1", "Review 1", "Gate", "Publish"],
        ["Merge"] = [WaitingToMerge, MergeIntoPoolBranch],
    };

    private static readonly string[] ChipStages = ["Qualify", "Implement", "Merge", "Verify dev", "Verify prod"];

    /// <summary>
    /// One entry per stage that can have chips. A stage's state is "current" when one of its chips is current, and
    /// null otherwise (the card's dot state stays). A running stored step is current; so is the slot's stage when no
    /// stored step runs (an older pool stores none), and "waiting to merge", which has no stored step.
    /// </summary>
    public static IReadOnlyList<PipelineStage> StagesOf(IReadOnlyList<AgentRunRecord> runs, PoolSlot? slot)
    {
        var chips = ChipStages.ToDictionary(s => s, _ => new List<PipelineSubStep>(), StringComparer.Ordinal);
        var ordered = runs.OrderBy(r => r.StartedAt).ThenBy(r => r.Id).ToList();
        var live = slot is { State: "running", Stage: { Length: > 0 } s } ? s : null;
        var slice = SliceOf(live);
        string? previous = null;

        // The attempts of Implement (task 762): a new pool run (another pipeline run id) or a new attempt within one starts the
        // next group. A run the pool resumed after a reboot keeps attempt 1 but has a new run id, so the attempt alone is not enough.
        var attempt = 0;
        (string? Run, int Attempt)? key = null;
        foreach (var run in ordered)
        {
            var stage = StageOf(run.Role) ?? previous ?? "Qualify";
            previous = stage;
            var chip = Chip(run);
            if (stage == "Implement")
            {
                var next = (run.PipelineRunId, run.Attempt ?? 1);
                if (key is null || key.Value != next)
                {
                    attempt++;
                    key = next;
                }

                chip = chip with { Attempt = attempt };
            }

            // Task 565: the running implementer round of a slice plan names its slice.
            chips[stage].Add(slice is not null && run.Running && run.Role == AgentRunRoles.Implementer ? chip with { Name = $"{chip.Name} ({slice})" } : chip);
        }

        if (live is not null && (live == PoolStages.MergeWait || !ordered.Any(r => r.Running)) && SlotChip(live) is ({ } liveStage, var name))
        {
            // The pool is past every stage before the live one.
            foreach (var earlier in DefaultChips.Keys.TakeWhile(k => k != liveStage).Where(k => chips[k].Count == 0))
            {
                chips[earlier].AddRange(DefaultChips[earlier].Select(n => new PipelineSubStep(n, DotState.Done)));
            }

            var list = chips[liveStage];
            if (list.Count == 0)
            {
                var defaults = DefaultChips[liveStage];
                var at = Array.IndexOf(defaults, name.StartsWith("Implementer (", StringComparison.Ordinal) ? "Implementer 1" : name);
                var before = at >= 0 ? defaults[..at] : defaults.TakeWhile(d => d != "Gate").ToArray(); // a later review round
                list.AddRange(before.Select(n => new PipelineSubStep(n, DotState.Done) { Attempt = liveStage == "Implement" ? Math.Max(1, attempt) : null }));
            }
            else if (name == MergeIntoPoolBranch && !list.Any(c => c.Name == WaitingToMerge))
            {
                list.Insert(0, new PipelineSubStep(WaitingToMerge, DotState.Done));
            }

            list.Add(new PipelineSubStep(name, DotState.Current, null, slot!.StageSince ?? slot.Since) { Attempt = liveStage == "Implement" ? Math.Max(1, attempt) : null });
        }

        // A merge waited for the lock first.
        var merge = chips["Merge"];
        if (merge.Any(c => c.Name == MergeIntoPoolBranch) && !merge.Any(c => c.Name == WaitingToMerge))
        {
            merge.Insert(0, new PipelineSubStep(WaitingToMerge, DotState.Done));
        }

        // What comes next stays pending, so the person sees the rest of the way. The pending chips belong to the last attempt:
        // a new attempt starts again at Implementer 1, so the chips of an earlier attempt do not count here.
        foreach (var (stage, defaults) in DefaultChips)
        {
            var list = LastAttempt(chips[stage]);
            var names = list.Select(c => Base(c.Name)).ToHashSet(StringComparer.Ordinal);
            var reached = list.Count == 0 ? -1 : list.Max(c => Array.IndexOf(defaults, Slot(Base(c.Name))));
            chips[stage].AddRange(defaults.Skip(reached + 1).Where(n => !names.Contains(n))
                .Select(n => new PipelineSubStep(n, DotState.Pending) { Attempt = stage == "Implement" ? Math.Max(1, attempt) : null }));
        }

        if (ordered.Count > 0 || live is not null)
        {
            chips["Verify dev"].Add(new PipelineSubStep(NotRunByThePool, Off));
            chips["Verify prod"].Add(new PipelineSubStep(NotRunByThePool, Off));
        }

        // A step of Implement that failed and was not run again successfully (the latest chip of that name is a problem) makes
        // Implement the problem step and keeps Merge pending: the work never reached Gate and Publish (task 626, owner 2 Dec).
        // Only the last attempt counts: an earlier attempt's failure was followed by a new one. A timed-out gate is paused, not a problem.
        var implementProblem = !chips["Implement"].Any(c => c.State == DotState.Current)
            && LastAttempt(chips["Implement"]).GroupBy(c => Base(c.Name)).Any(g => g.Last().State == DotState.Problem);

        string? StateFor(string stage) =>
            chips[stage].Any(c => c.State == DotState.Current) ? DotState.Current
            : stage == "Implement" && implementProblem ? DotState.Problem
            : stage == "Merge" && implementProblem ? DotState.Pending
            : null;

        return ChipStages.Select(s => new PipelineStage(s, StateFor(s), chips[s])).ToList();
    }

    /// <summary>True when a chip is current: the panel then refreshes by itself.</summary>
    public static bool IsLive(IReadOnlyList<PipelineStage> stages) => stages.Any(s => s.SubSteps.Any(c => c.State == DotState.Current));

    /// <summary>The stepper stage of a stored role (triage: Qualify, implementer and reviewer: Implement); null for one without a stage.</summary>
    public static string? StageOfRole(string role) => StageOf(role);

    private static string? StageOf(string role) => role switch
    {
        AgentRunRoles.Triage => "Qualify",
        AgentRunRoles.Setup or AgentRunRoles.RedTest or AgentRunRoles.GoalCheck or AgentRunRoles.Implementer or AgentRunRoles.Conflicts or AgentRunRoles.Reviewer or AgentRunRoles.SecondOpinion or AgentRunRoles.Gate or AgentRunRoles.Publish => "Implement",
        AgentRunRoles.Merge => "Merge",
        _ => null,
    };

    private static PipelineSubStep Chip(AgentRunRecord run)
    {
        var name = run.Role switch
        {
            AgentRunRoles.Triage => "Triage",
            AgentRunRoles.Setup => "Setup",
            AgentRunRoles.RedTest => "Red Test",
            AgentRunRoles.Implementer => $"Implementer {run.Round ?? 1}",
            AgentRunRoles.Reviewer => $"Review {run.Round ?? 1}",
            AgentRunRoles.SecondOpinion => "Second opinion",
            AgentRunRoles.Conflicts => "Conflicts",
            AgentRunRoles.GoalCheck => $"Goal check {run.Round ?? 1}",
            AgentRunRoles.Gate => "Gate",
            AgentRunRoles.Publish => "Publish",
            AgentRunRoles.Merge => MergeIntoPoolBranch,
            AgentRunRoles.Master => "Pool master",
            _ => run.Role,
        };
        if (run.Attempt is > 1 && run.Role is not (AgentRunRoles.Merge or AgentRunRoles.Triage))
        {
            name += $" (attempt {run.Attempt})";
        }

        // A skipped step (it has its reason in Error) did not run: it shows as off, not as a problem. A gate that ran out of
        // time judged nothing (the machine was too slow): it is paused like a usage limit, not a failure of the task.
        var timedOut = GateTimedOut(run);
        var state = run.Running ? DotState.Current : run.Skipped ? Off : run.Succeeded == true ? DotState.Done
            : run.StoppedByUsageLimit || timedOut ? DotState.Paused : DotState.Problem;
        string? note = timedOut ? GateTimedOutNote : null, hint = null;
        if (run.Role == AgentRunRoles.Gate && !run.Running && !timedOut)
        {
            (state, note, hint) = GateNote(run, state);
        }

        return new PipelineSubStep(name, state, run.EndedAt is { } end ? Duration(end - run.StartedAt) : null, run.Running ? run.StartedAt : null,
            run.EndedAt is { } ended ? Math.Max(0, (int)Math.Round((ended - run.StartedAt).TotalSeconds)) : null, note, hint);
    }

    /// <summary>Task 653: a gate fixed in a fix round (done) or rejected after one (problem) says so on its pill.</summary>
    private static (string State, string? Note, string? Hint) GateNote(AgentRunRecord run, string state)
    {
        var count = RoundCount(run.Details);
        var rounds = count is null ? null : count == 1 ? "1 fix round" : $"{count} fix rounds";
        var fixedRounds = count is null ? "a fix round" : rounds;
        switch (run.Outcome)
        {
            case "fixed-after-review":
                return (DotState.Done, "fixed after review" + (count is null ? "" : ", " + run.Details!.Trim()),
                    $"the reviewer asked for changes; {fixedRounds} fixed them");
            case "fixed-after-tests":
                return (DotState.Done, "fixed after tests" + (count is null ? "" : ", " + run.Details!.Trim()),
                    $"the build or the tests failed on a clean checkout; {fixedRounds} fixed them");
            case "rejected-after-fix":
                var first = run.Error?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var head = $"rejected after {fixedRounds}";
                return (DotState.Problem, count is null ? "rejected after a fix round" : head, head + "." + (first is null ? "" : " " + first));
            default:
                return (state, null, null);
        }
    }

    /// <summary>The number a Details text such as "2 rounds" starts with, or null.</summary>
    private static int? RoundCount(string? details)
    {
        var text = details?.TrimStart() ?? "";
        var digits = new string(text.TakeWhile(char.IsAsciiDigit).ToArray());
        return digits.Length > 0 && int.TryParse(digits, out var n) ? n : null;
    }

    /// <summary>The note of a gate chip that ran out of time.</summary>
    public const string GateTimedOutNote = "gate timed out, not judged";

    /// <summary>A finished gate run that ended by <c>gate.commandTimeoutMinutes</c> rather than by a verdict.</summary>
    private static bool GateTimedOut(AgentRunRecord run) =>
        run.Role == AgentRunRoles.Gate && run.Succeeded == false && Autopilot.Core.Facts.GateTimeout.Reason(run.Error) is not null;

    /// <summary>The attempt of a chip from its name: N for "Gate (attempt N)", 1 without the suffix.</summary>
    private static int AttemptOf(string name)
    {
        var at = name.IndexOf(" (attempt ", StringComparison.Ordinal);
        return at >= 0 && int.TryParse(name.AsSpan(at + 10).TrimEnd(')'), out var n) ? n : 1;
    }

    /// <summary>
    /// The chips of the last attempt: from its first chip on. An Implement chip knows its attempt; elsewhere it is read from
    /// the name, and chips with no suffix after the first of the last attempt (such as the live one) belong to it.
    /// </summary>
    private static List<PipelineSubStep> LastAttempt(List<PipelineSubStep> list)
    {
        static int Of(PipelineSubStep c) => c.Attempt ?? AttemptOf(c.Name);
        var last = list.Count == 0 ? 1 : list.Max(Of);
        var from = last > 1 ? list.FindIndex(c => Of(c) == last) : 0;
        return list.GetRange(from, list.Count - from);
    }

    /// <summary>The chip of a slot stage: its stage and name. Null stage for a stage word this page does not know.</summary>
    private static (string? Stage, string Name) SlotChip(string stage) => stage switch
    {
        PoolStages.Triage => ("Qualify", "Triage"),
        PoolStages.Implementer => ("Implement", "Implementer 1"),
        _ when SliceOf(stage) is { } slice => ("Implement", "Implementer (" + slice + ")"),
        PoolStages.Gate => ("Implement", "Gate"),
        PoolStages.MergeWait => ("Merge", WaitingToMerge),
        PoolStages.Merging => ("Merge", MergeIntoPoolBranch),
        _ when stage.StartsWith("reviewer round ", StringComparison.Ordinal) => ("Implement", "Review " + stage["reviewer round ".Length..]),
        _ => (null, stage),
    };

    /// <summary>"slice K of N: title" of a slot stage written by <see cref="PoolStages.Slice"/>, or null for any other stage.</summary>
    private static string? SliceOf(string? stage) =>
        stage is not null && stage.StartsWith(PoolStages.Implementer + ", slice ", StringComparison.Ordinal) ? stage[(PoolStages.Implementer.Length + 2)..] : null;

    /// <summary>The default chip a stored chip stands for: every implementer round for "Implementer 1", every review for "Review 1".</summary>
    private static string Slot(string name) =>
        name.StartsWith("Implementer ", StringComparison.Ordinal) || name == "Conflicts" ? "Implementer 1"
        : name.StartsWith("Review ", StringComparison.Ordinal) ? "Review 1"
        : name;

    /// <summary>A chip name without its attempt suffix: "Gate" for "Gate (attempt 2)".</summary>
    private static string Base(string name)
    {
        var at = name.IndexOf(" (attempt ", StringComparison.Ordinal);
        return at >= 0 ? name[..at] : name;
    }

    private static string Duration(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{(int)Math.Round(span.TotalMinutes)} min" : $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))} s";
}
