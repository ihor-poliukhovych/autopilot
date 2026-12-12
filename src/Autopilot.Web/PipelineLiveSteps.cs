using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>
/// The live sub-steps (chips) of the stepper, task 452 and D-032: built from the stored steps of the task (D-030) and
/// the stage the running pool writes on the task's slot (<see cref="PoolStages"/>). The stages are the display steps
/// of <see cref="PipelineDisplaySteps"/> (Intake to Done), keyed by their ids; only their chips depend on who ran the task.
/// A role or a slot stage reads as its step through <see cref="PipelineDisplaySteps.IdOf"/>.
/// </summary>
public static class PipelineLiveSteps
{
    // The names of the chips (ADR 0134). Only the chips the project's pipeline runs are drawn.
    public const string Setup = "Setup";
    public const string RedTest = "Red test";
    public const string Code = "Code";
    public const string Fix = "Fix";
    public const string GreenTest = "Green test";
    public const string GoalCheck = "Goal check";
    public const string Conflicts = "Conflicts";
    public const string ReviewName = "Review";
    public const string NeedsFix = "Needs fix";
    public const string Approved = "Approved";
    public const string SecondOpinion = "2nd opinion";

    /// <summary>A fix round the reviewer asked for (#495): the implementer run right after a review round, shown in Review between the rounds.</summary>
    public const string FixRound = "Fix round";
    /// <summary>
    /// With <c>publisher.draft</c> false the pull request chip reads "PR". Its name stays <see cref="DraftPr"/>, the key the steps
    /// are matched by.
    /// </summary>
    public static IReadOnlyList<PipelineStage> Worded(IReadOnlyList<PipelineStage> stages, bool draft) => draft
        ? stages
        : [.. stages.Select(stage => stage with { SubSteps = [.. stage.SubSteps.Select(c => Base(c.Name) == DraftPr ? c with { Label = c.Label ?? PlainPr } : c)] })];

    public const string PlainPr = "PR";
    public const string Compile = "Compile";
    public const string Tests = "Tests";
    public const string Security = "Security";
    public const string Size = "Size";
    public const string Paths = "Paths";
    public const string DraftPr = "Draft PR";
    public const string GateWait = "Waiting";
    public const string PoolBranch = "Pool branch";
    public const string Recheck = "Recheck";
    public const string MergedName = "Merged";

    /// <summary>A chip of a step the project or the executor does not run.</summary>
    public const string Off = "off";

    private const string Triage = PipelineDisplaySteps.Triage;
    private const string Build = PipelineDisplaySteps.Build;
    private const string Review = PipelineDisplaySteps.Review;
    private const string Approve = PipelineDisplaySteps.Approve;
    private const string Merge = PipelineDisplaySteps.Merge;
    private const string Verify = PipelineDisplaySteps.Verify;

    /// <summary>
    /// The chips of a step before anything ran, by step id: the steps the project's pipeline runs, in order. Build is Red test, Fix, Green test
    /// when the task is test-first, else Code; Setup only with a setup command. Review adds the 2nd opinion when it is on. Approve is the gate's
    /// checks and the draft pull request, Security only in the full pipeline. Merge is Pool branch (when the pool merges) and Recheck (full), then Merged.
    /// Verify's chips come from the labels (<see cref="VerifyChips"/>).
    /// </summary>
    public static IReadOnlyList<string> DefaultsOf(string stage, PipelineShape shape, bool byPool, bool? testFirstOverride = null)
    {
        // Test-first by the pipeline, unless the caller knows better (a Red test that was skipped).
        var testFirst = testFirstOverride ?? shape.Full;
        return stage switch
        {
            Triage => ["Triage"],
            PipelineDisplaySteps.Spec => ["Spec"],
            Build => [.. (shape.Setup ? [Setup] : Array.Empty<string>()), .. testFirst ? new[] { RedTest, Fix, GreenTest } : [Code]],
            Review => [ReviewName, .. shape.SecondOpinion ? new[] { SecondOpinion } : []],
            Approve => [Compile, Tests, .. shape.Full ? new[] { Security } : [], Size, Paths, DraftPr],
            Merge => [.. byPool ? new[] { PoolBranch } : [], .. byPool && shape.Full ? new[] { Recheck } : [], MergedName],
            _ => [],
        };
    }

    /// <summary>The chips of every step that has default ones, for a caller that does not know the project (every step, the simple pipeline, the pool merging).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> DefaultChips = new[] { Triage, PipelineDisplaySteps.Spec, Build, Review, Approve, Merge }
        .ToDictionary(id => id, id => DefaultsOf(id, PipelineShape.Legacy, true).ToArray());

    /// <summary>The steps that can have chips, in order (the registry's order, without the ones that never have any).</summary>
    private static readonly string[] ChipStages = [.. PipelineDisplaySteps.All.Select(s => s.Id).Where(id => DefaultChips.ContainsKey(id) || id == Verify)];

    /// <summary>The stages that have default chips, in order.</summary>
    private static readonly string[] DefaultStages = [.. ChipStages.Where(DefaultChips.ContainsKey)];

    /// <summary>
    /// The two chips of Verify, dev and prod, from the verified labels: passed when its label is on (<c>verified:prod</c>
    /// implies <c>verified:dev</c>); running, which means it needs a person, when it is that sub-step's turn and
    /// <paramref name="due"/> says Verify is waiting for a person; otherwise waiting.
    /// </summary>
    public static List<PipelineSubStep> VerifyChips(IReadOnlyList<string>? labels, bool due, PipelineShape? shape = null)
    {
        shape ??= PipelineShape.Legacy;
        bool Has(string l) => (labels ?? []).Any(x => string.Equals(x.Trim(), l, StringComparison.OrdinalIgnoreCase));
        var prod = Has(PipelineSteps.VerifiedProd);
        var dev = Has(PipelineSteps.VerifiedDev) || prod;
        var names = PipelineDisplaySteps.Find(Verify)!.SubSteps;
        // Only the environments the project verifies get a chip; prod waits for dev only when dev is verified too.
        var chips = new List<PipelineSubStep>();
        if (shape.Dev) chips.Add(new PipelineSubStep(names[0].Name, dev ? DotState.Done : due ? DotState.Current : DotState.Pending));
        if (shape.Prod) chips.Add(new PipelineSubStep(names[1].Name, prod ? DotState.Done : due && (dev || !shape.Dev) ? DotState.Current : DotState.Pending));
        return chips;
    }

    /// <summary>
    /// One entry per step that can have chips. A step's state is "current" when one of its chips is current, and
    /// null otherwise (the card's dot state stays). A running stored step is current; so is the slot's stage when no
    /// stored step runs (an older pool stores none), and "waiting to merge", which has no stored step. Verify is only
    /// listed when <paramref name="labels"/> are given: its two chips read the verified labels, and the card holds them.
    /// </summary>
    public static IReadOnlyList<PipelineStage> StagesOf(IReadOnlyList<AgentRunRecord> runs, PoolSlot? slot, IReadOnlyList<string>? labels = null, bool verifyDue = false, PipelineShape? shape = null, bool byPool = false, bool? specApplies = null,
        IReadOnlyDictionary<string, bool>? gateChecks = null)
    {
        shape ??= PipelineShape.Legacy;
        // Test-first when the pipeline is full and Red test was not skipped, or when a Red test ran anyway.
        var testFirst = runs.Any(r => r.Role == AgentRunRoles.RedTest && !r.Skipped) || (shape.Full && !runs.Any(r => r.Role == AgentRunRoles.RedTest && r.Skipped));
        var implName = testFirst ? Fix : Code;
        var chips = ChipStages.ToDictionary(s => s, _ => new List<PipelineSubStep>(), StringComparer.Ordinal);
        // The fix step of a test-first Build stores its run under its step id: it is the implementer, and its chip reads "Fix" (#488).
        var ordered = runs.OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
            .Select(r => r.Role == Autopilot.Core.Pipeline.AutopilotPipeline.FixStepId ? r with { Role = AgentRunRoles.Builder } : r).ToList();
        // A merge whose check ran stores it as a step of its own; an older merge step covered the check too.
        var hasRecheckRun = ordered.Any(r => r.Role == AgentRunRoles.Recheck);
        var live = slot is { State: "running", Stage: { Length: > 0 } s } ? s : null;
        var slice = SliceOf(live);
        string? previous = null;

        // The attempts of Build (task 762): a new pool run (another pipeline run id) or a new attempt within one starts the
        // next group. A run the pool resumed after a reboot keeps attempt 1 but has a new run id, so the attempt alone is not enough.
        var attempt = 0;
        (string? Run, int Attempt)? key = null;

        // The number a chip of a step that has attempts carries; null for the other steps.
        int? AttemptFor(string stage) => AttemptAware(stage) ? Math.Max(1, attempt) : null;

        // The chips of the last attempt of a step. Build, Review and Approve know the number, so a step an earlier attempt
        // reached but the last one has not yet is empty here, not a copy of the old chips.
        List<PipelineSubStep> Latest(string stage)
        {
            var list = LastAttempt(chips[stage]);
            return AttemptAware(stage) ? list.Where(c => (c.Attempt ?? AttemptOf(c.Name)) >= Math.Max(1, attempt)).ToList() : list;
        }

        // A pool merge shows the Pool branch chip; a task nobody merged by pool has only Merged.
        byPool |= ordered.Any(r => r.Role == AgentRunRoles.Merge) || live is PoolStages.MergeWait or PoolStages.Merging;
        var round = 1;

        // The fix rounds the reviewer asked for, counted per pipeline run and attempt (#495).
        var fixRounds = new Dictionary<(string?, int), int>();

        for (var at = 0; at < ordered.Count; at++)
        {
            var run = ordered[at];
            var stage = StageOf(run.Role) ?? previous ?? Triage;
            previous = stage;
            // A review round that was followed by another implementer round of the same pipeline run asked for a fix.
            var needsFix = run.Role == AgentRunRoles.Reviewer && ordered.Skip(at + 1).Any(r => r.Role == AgentRunRoles.Builder && r.PipelineRunId == run.PipelineRunId);
            var chip = Chip(run, implName, needsFix);
            // An implementer run right after a review round of the same pipeline run and attempt is the fix that round asked for. It stays
            // a round of Build, and Review shows it too, between its rounds (#495): display only, it never sets Review's state.
            PipelineSubStep? fixInReview = null;
            if (run.Role == AgentRunRoles.Builder && PreviousOfRun(ordered, at) is { Role: AgentRunRoles.Reviewer })
            {
                var fixKey = (run.PipelineRunId, run.Attempt ?? 1);
                var fixNumber = fixRounds[fixKey] = fixRounds.GetValueOrDefault(fixKey) + 1;
                fixInReview = chip with { Name = FixRound + Suffix(chip.Name), Label = $"Fix round {fixNumber}" };
            }

            // A run with no stored round is numbered by its place among the same role's runs of its pipeline run.
            round = run.Role is AgentRunRoles.Builder or AgentRunRoles.Reviewer
                ? run.Round ?? ordered.Take(at).Count(r => r.Role == run.Role && r.PipelineRunId == run.PipelineRunId) + 1
                : run.Role == AgentRunRoles.RedTest ? 1 : round;
            chip = chip with { Round = stage is Build or Review ? round : null };
            if (run.Role == AgentRunRoles.Reviewer)
            {
                chip = chip with { Label = ReviewLabel(run, round, needsFix) };
            }

            if (AttemptAware(stage))
            {
                // Review and Approve chips carry the number too, so a failure of an earlier attempt is not read as the last one's.
                var next = (run.PipelineRunId, run.Attempt ?? 1);
                if (key is null || key.Value != next)
                {
                    attempt++;
                    key = next;
                }

                chip = chip with { Attempt = attempt };
            }

            if (fixInReview is not null)
            {
                chips[Review].Add(fixInReview with { Attempt = chip.Attempt, Round = chip.Round });
            }

            // A gate that passed is its checks: Compile, Tests, Security (full only), Size and Paths all passed.
            if (run.Role == AgentRunRoles.Approve && chip.State == DotState.Done)
            {
                var checks = DefaultsOf(Approve, shape, byPool).TakeWhile(n => n != DraftPr).ToList();
                chips[stage].AddRange(checks.Select((n, k) => k == 0 ? chip with { Name = n } : new PipelineSubStep(n, DotState.Done) { Attempt = chip.Attempt }));
                continue;
            }

            // Full (ADR 0152): the pool's merge builds and tests the merge result before it keeps it, so its stored step is
            // Pool branch and Recheck. A merge that was kept passed both; one the check after it undid merged but failed Recheck.
            if (run.Role == AgentRunRoles.Merge && shape.Full && !run.Running && !hasRecheckRun)
            {
                if (chip.State == DotState.Done)
                {
                    chips[stage].AddRange([chip, new PipelineSubStep(Recheck, DotState.Done)]);
                    continue;
                }

                if (chip.State == DotState.Problem && run.Error?.StartsWith(Autopilot.Core.Pool.IntegrationService.VerifyFailedPrefix, StringComparison.Ordinal) == true)
                {
                    chips[stage].AddRange([chip with { State = DotState.Done }, new PipelineSubStep(Recheck, DotState.Problem, chip.Time, null, chip.Seconds) { Hint = run.Error }]);
                    continue;
                }
            }

            // Task 565: the running implementer round of a slice plan names its slice.
            chips[stage].Add(slice is not null && run.Running && run.Role == AgentRunRoles.Builder ? chip with { Name = $"{chip.Name} ({slice})" } : chip);
        }

        // The slot lags behind a merge that has just ended: it says "merging" while the stored merge and check are done and the pool
        // still records the result. "Merged" is the part that runs then, so Merge stays current and never falls back to not started
        // (#493). A run that ended before the slot entered "merging" is an earlier merge.
        var mergedAt = live == PoolStages.Merging && ordered.LastOrDefault(r => r.Role is AgentRunRoles.Merge or AgentRunRoles.Recheck) is { Running: false, Succeeded: true, EndedAt: { } ended }
            && ended >= (slot!.StageSince ?? slot.Since) ? ended : (DateTimeOffset?)null;
        (string? Stage, string Name, int? Round) slotChip = mergedAt is not null ? (Merge, MergedName, null) : live is null ? default : SlotChip(live, implName);
        if (live is not null && (mergedAt is not null || live == PoolStages.MergeWait || !ordered.Any(r => r.Running)) && slotChip is ({ } liveStage, var name, var liveRound))
        {
            // The pool is past every stage before the live one.
            foreach (var earlier in DefaultStages.TakeWhile(k => k != liveStage).Where(k => chips[k].Count == 0))
            {
                chips[earlier].AddRange(DefaultsOf(earlier, shape, byPool, testFirst).Select(n => new PipelineSubStep(n, DotState.Done)));
            }

            var list = chips[liveStage];
            // The slot says "build" for the whole step: of a test-first Build, the first part with no run yet is the one that runs.
            // When every part has run, the slot means a fix round, which is the implementer's.
            if (testFirst && name == implName && liveStage == Build)
            {
                name = new[] { RedTest, implName, GreenTest }.FirstOrDefault(part => !list.Any(c => Base(c.Name) == part)) ?? implName;
            }

            if (list.Count == 0)
            {
                var defaults = DefaultsOf(liveStage, shape, byPool, testFirst).ToList();
                var at = defaults.IndexOf(name.StartsWith(implName + " (", StringComparison.Ordinal) ? implName : name);
                var before = at >= 0 ? defaults.Take(at) : [];
                list.AddRange(before.Select(n => new PipelineSubStep(n, DotState.Done) { Attempt = AttemptFor(liveStage) }));
            }

            // The slot says the step runs again (a fix round, the green test after it): its chip of the same name is that step, not a second one (#488).
            var liveAttempt = AttemptFor(liveStage);
            list.RemoveAll(c => Base(c.Name) == name && (c.Attempt ?? AttemptOf(c.Name)) == (liveAttempt ?? AttemptOf(c.Name)));
            list.Add(new PipelineSubStep(name, DotState.Current, null, mergedAt ?? slot!.StageSince ?? slot.Since)
            {
                Attempt = liveAttempt, Round = liveRound, Label = liveStage == Review && name == ReviewName && liveRound is { } r ? $"Round {r}" : null,
            });
        }

        ShowGateChecks(chips[Approve], DefaultsOf(Approve, shape, byPool).TakeWhile(n => n != DraftPr).ToList(), gateChecks,
            fixRunning: ordered.Any(r => r.Running && r.Role is not (AgentRunRoles.Approve or AgentRunRoles.ApproveWait)));

        // What comes next stays pending, so the person sees the rest of the way. The pending chips belong to the last attempt:
        // a new attempt starts again at the first Build chip, so the chips of an earlier attempt do not count here.
        // A pending Build or Review chip belongs to the latest round of the Build chips so far.
        int? PendingRound(string stage) => stage is Build or Review ? Math.Max(1, chips[Build].Select(c => c.Round ?? 1).DefaultIfEmpty(1).Max()) : null;

        foreach (var stage in DefaultStages)
        {
            var defaults = DefaultsOf(stage, shape, byPool, testFirst).ToList();
            var list = Latest(stage);
            var names = list.Select(c => Base(c.Name)).ToHashSet(StringComparer.Ordinal);
            var reached = list.Count == 0 ? -1 : list.Max(c => defaults.IndexOf(Slot(Base(c.Name), implName)));
            chips[stage].AddRange(defaults.Skip(reached + 1).Where(n => !names.Contains(n))
                .Select(n => new PipelineSubStep(n, DotState.Pending) { Attempt = AttemptFor(stage), Round = PendingRound(stage) }));
        }

        chips[Verify].AddRange(VerifyChips(labels, verifyDue, shape));

        // A task triaged again keeps one Triage chip, the latest one: the earlier triages stay in the log.
        var triageChips = chips[Triage];
        var lastTriage = triageChips.FindLast(c => c.Name == "Triage");
        triageChips.RemoveAll(c => c.Name == "Triage" && !ReferenceEquals(c, lastTriage));

        // Spec is one sub-step: the run that did something, else (nothing ran) the pending default.
        var specChips = chips[PipelineDisplaySteps.Spec];
        var specRan = specChips.Any(c => c.State != Off && c.State != DotState.Pending);
        if (specRan) specChips.RemoveAll(c => c.State is Off or DotState.Pending);
        specChips.RemoveRange(Math.Min(1, specChips.Count), Math.Max(0, specChips.Count - 1));
        specApplies ??= true;
        var showSpec = shape.Spec && (specRan || specApplies == true && !runs.Any(r => r.Role == AgentRunRoles.Spec));

        // A step of Build, Review or Approve that failed and was not run again successfully (the latest chip of that name is a
        // problem) makes that step the problem step and keeps Merge pending: the work never reached the merge (task 626, owner 2 Dec).
        // Each step reads its own chips. Only the last attempt counts: an earlier attempt's failure was followed by a new one.
        // A timed-out gate is paused, not a problem.
        // A fix round shown in Review is Build's chip: it never makes Review current or failed (#495).
        static bool Own(PipelineSubStep c) => Base(c.Name) != FixRound;
        bool Failed(string stage) => !chips[stage].Where(Own).Any(c => c.State == DotState.Current)
            && Latest(stage).Where(Own).GroupBy(c => Base(c.Name)).Any(g => g.Last().State == DotState.Problem);
        var anyProblem = new[] { Build, Review, Approve }.Any(Failed);

        // The furthest step that has started. A step before it that did not fail is passed, whatever the card's dot still says (#488):
        // the card keeps Build current for as long as the run is active.
        var order = DefaultStages.ToList();
        var furthest = order.FindLastIndex(k => Latest(k).Where(Own).Any(c => c.State is DotState.Current or DotState.Done or DotState.Problem or DotState.Paused));
        bool Passed(string stage) => order.IndexOf(stage) is var i && i >= 0 && i < furthest
            && Latest(stage).Any(c => c.State == DotState.Done) && !Latest(stage).Any(c => c.State == DotState.Paused) && !Failed(stage);

        string? StateFor(string stage) =>
            chips[stage].Where(Own).Any(c => c.State == DotState.Current) ? DotState.Current
            : stage is Build or Review or Approve && Failed(stage) ? DotState.Problem
            : stage == PipelineDisplaySteps.Spec && specRan && chips[stage].All(c => c.State == DotState.Done) ? DotState.Done
            : stage == Merge && anyProblem ? DotState.Pending
            : Passed(stage) ? DotState.Done
            : null;

        // Verify reads the labels, which the caller must give; without them the card's own chips stay. A project that verifies nothing has no Verify,
        // and Spec is listed only when the project has it.
        return ChipStages.Where(s => (s != Verify || (labels is not null && shape.HasVerify)) && (s != PipelineDisplaySteps.Spec || showSpec))
            .Select(s => new PipelineStage(PipelineDisplaySteps.NameOf(s)!, StateFor(s), chips[s], s)).ToList();
    }

    /// <summary>
    /// A gate that runs shows its checks instead of one "Gate" row (#488): a check the gate has reported is passed or failed, the
    /// first one it has not is the one running, the rest wait. A gate that failed shows the same rows when a check of theirs failed;
    /// a rejection for another reason keeps the "Gate" row with its note.
    /// </summary>
    private static void ShowGateChecks(List<PipelineSubStep> list, List<string> checks, IReadOnlyDictionary<string, bool>? reported, bool fixRunning)
    {
        var at = list.FindLastIndex(c => Base(c.Name) == "Gate");
        if (at < 0)
        {
            return;
        }

        var gate = list[at];
        bool? Of(string check) => reported is not null && reported.TryGetValue(check, out var ok) ? ok : null;
        var running = gate.State == DotState.Current;
        if (!running && !(gate.State == DotState.Problem && checks.Any(c => Of(c) == false)))
        {
            return;
        }

        var next = running && !fixRunning ? checks.FirstOrDefault(c => Of(c) is null) : null;
        var firstFailed = checks.FirstOrDefault(c => Of(c) == false);
        list.RemoveAt(at);
        list.InsertRange(at, checks.Select(check =>
        {
            var state = Of(check) is { } ok ? ok ? DotState.Done : DotState.Problem : check == next ? DotState.Current : DotState.Pending;
            var chip = new PipelineSubStep(check, state, null, state == DotState.Current ? gate.Since : null) { Attempt = gate.Attempt };
            return !running && check == firstFailed ? chip with { Note = gate.Note, Hint = gate.Hint, Time = gate.Time, Seconds = gate.Seconds } : chip;
        }));
    }

    /// <summary>
    /// The draft pull request of a single-task run on the Merge step (#495): a first chip "Draft PR" that links to it, and a "Merged" chip
    /// that is done once the tracker says the pull request was completed, or a problem when it was abandoned (closed without a merge).
    /// The Approve step's "Draft PR" chip links to it too. <paramref name="status"/> is the tracker's word (<see cref="DraftMerges"/>),
    /// null when it is unknown. No address: the stages stay as they are.
    /// </summary>
    public static IReadOnlyList<PipelineStage> WithDraftPullRequest(IReadOnlyList<PipelineStage> stages, string? pullRequest, string? status, bool draft = true)
    {
        if (string.IsNullOrWhiteSpace(pullRequest))
        {
            return Worded(stages, draft);
        }

        var number = System.Text.RegularExpressions.Regex.Match(pullRequest, @"(\d+)/?$") is { Success: true } m ? m.Groups[1].Value : null;
        var word = draft ? DraftPr : PlainPr;
        var label = number is null ? word : $"{word} {number}";
        return [.. Worded(stages, draft).Select(stage =>
        {
            if (stage.Id == Approve)
            {
                return stage with { SubSteps = [.. stage.SubSteps.Select(c => Base(c.Name) == DraftPr && c.State == DotState.Done ? c with { Href = pullRequest } : c)] };
            }

            if (stage.Id != Merge)
            {
                return stage;
            }

            var merged = status == DraftMerges.Completed;
            var closed = status == DraftMerges.Abandoned;
            var chips = new List<PipelineSubStep> { new(DraftPr, DotState.Done) { Label = label, Href = pullRequest, Hint = closed ? "closed without a merge" : merged ? "merged" : "waits for a person to merge it" } };
            chips.AddRange(stage.SubSteps.Where(c => Base(c.Name) != DraftPr).Select(c => Base(c.Name) != MergedName ? c
                : merged ? c with { State = DotState.Done, Href = pullRequest }
                : closed ? c with { State = DotState.Problem, Note = "closed without a merge", Hint = $"The {(draft ? "draft " : string.Empty)}pull request was abandoned on the tracker: closed without a merge" }
                : c));
            return stage with { SubSteps = chips, State = merged ? DotState.Done : closed ? DotState.Problem : stage.State };
        })];
    }

    /// <summary>True when a chip is current: the panel then refreshes by itself.</summary>
    public static bool IsLive(IReadOnlyList<PipelineStage> stages) => stages.Any(s => s.SubSteps.Any(c => c.State == DotState.Current));

    /// <summary>The step id of a stored role (triage: triage, implementer: build, reviewer: review, gate: approve); null for one without a step.</summary>
    public static string? StageOfRole(string role) => StageOf(role);

    /// <summary>The steps whose chips are counted in attempts: a new attempt starts again at Build.</summary>
    private static bool AttemptAware(string stage) => stage is Build or Review or Approve;

    /// <summary>The role map lives in Core: <see cref="PipelineDisplaySteps.IdOf"/> reads a role name like any stored stage name.</summary>
    private static string? StageOf(string role) => PipelineDisplaySteps.IdOf(role);

    private static PipelineSubStep Chip(AgentRunRecord run, string implName, bool needsFix)
    {
        var name = run.Role switch
        {
            AgentRunRoles.Triage => "Triage",
            AgentRunRoles.Spec => "Spec",
            AgentRunRoles.Setup => Setup,
            AgentRunRoles.RedTest => RedTest,
            AgentRunRoles.Builder => implName,
            AgentRunRoles.GreenTest => GreenTest,
            // The reviewer's verdict: a round the next implementer round followed asked for a fix; a round that passed approved.
            // The verdict the pipeline stored on the step wins (#495); a step stored before it reads what followed it.
            AgentRunRoles.Reviewer => run.Running || run.Succeeded != true ? ReviewName
                : run.Outcome == ReviewerOutcomes.ChangesAsked ? NeedsFix : run.Outcome == ReviewerOutcomes.Approved ? Approved
                : needsFix ? NeedsFix : Approved,
            AgentRunRoles.SecondOpinion => SecondOpinion,
            AgentRunRoles.Conflicts => Conflicts,
            AgentRunRoles.GoalCheck => GoalCheck,
            AgentRunRoles.Approve => "Gate",
            AgentRunRoles.ApproveWait => GateWait,
            AgentRunRoles.DraftPr => DraftPr,
            AgentRunRoles.Merge => PoolBranch,
            AgentRunRoles.Recheck => Recheck,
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
        if (run.Role == AgentRunRoles.Approve && !run.Running && !timedOut)
        {
            (state, note, hint) = GateNote(run, state);
        }

        // The check of the merge result says on its chip why the merge was undone.
        if (run.Role == AgentRunRoles.Recheck && state == DotState.Problem)
        {
            hint = run.Error;
        }

        return new PipelineSubStep(name, state, run.EndedAt is { } end ? Duration(end - run.StartedAt) : null, run.Running ? run.StartedAt : null,
            run.EndedAt is { } ended ? Math.Max(0, (int)Math.Round((ended - run.StartedAt).TotalSeconds)) : null, note, hint)
        {
            // The model the run itself recorded (#495), not the configured one; a step with no agent has none.
            Model = AgentRunRoles.IsHarnessStep(run.Role) || string.IsNullOrWhiteSpace(run.Model) ? null : run.Model,
        };
    }

    /// <summary>The run before <paramref name="at"/> of the same pipeline run and attempt, or null.</summary>
    private static AgentRunRecord? PreviousOfRun(List<AgentRunRecord> ordered, int at)
    {
        var run = ordered[at];
        for (var k = at - 1; k >= 0; k--)
        {
            var before = ordered[k];
            if (before.PipelineRunId == run.PipelineRunId && (before.Attempt ?? 1) == (run.Attempt ?? 1))
            {
                return before;
            }
        }

        return null;
    }

    /// <summary>The attempt suffix of a chip name (" (attempt 2)"), or empty.</summary>
    private static string Suffix(string name)
    {
        var at = name.IndexOf(" (attempt ", StringComparison.Ordinal);
        return at >= 0 ? name[at..] : string.Empty;
    }

    /// <summary>
    /// What a review round says on its chip (#495): "Round 1: changes asked, 2 findings" or "Round 2: approved". The verdict and the count
    /// are the ones the pipeline stored on the reviewer step (<see cref="ReviewerOutcomes"/>); a step stored before that says only what
    /// followed it (another implementer round: changes asked). A round that runs or failed has no verdict.
    /// </summary>
    private static string ReviewLabel(AgentRunRecord run, int round, bool needsFix)
    {
        var head = $"Round {round}";
        if (run.Running || run.Succeeded != true)
        {
            return head;
        }

        var count = RoundCount(run.Details) is { } n and > 0 ? ", " + ReviewerOutcomes.Details(n) : "";
        return run.Outcome switch
        {
            ReviewerOutcomes.Approved => $"{head}: approved{count}",
            ReviewerOutcomes.ChangesAsked => $"{head}: changes asked{count}",
            _ => needsFix ? $"{head}: changes asked" : $"{head}: approved",
        };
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
        run.Role == AgentRunRoles.Approve && run.Succeeded == false && Autopilot.Core.Facts.GateTimeout.Reason(run.Error) is not null;

    /// <summary>The attempt of a chip from its name: N for "Gate (attempt N)", 1 without the suffix.</summary>
    private static int AttemptOf(string name)
    {
        var at = name.IndexOf(" (attempt ", StringComparison.Ordinal);
        return at >= 0 && int.TryParse(name.AsSpan(at + 10).TrimEnd(')'), out var n) ? n : 1;
    }

    /// <summary>
    /// The chips of the last attempt: from its first chip on. A Build, Review or Approve chip knows its attempt; elsewhere it is read from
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
    private static (string? Stage, string Name, int? Round) SlotChip(string stage, string implName) => stage switch
    {
        PoolStages.Triage => (Triage, "Triage", null),
        PoolStages.Spec => (PipelineDisplaySteps.Spec, "Spec", null),
        PoolStages.Build => (Build, implName, 1),
        _ when SliceOf(stage) is { } slice => (Build, implName + " (" + slice + ")", 1),
        PoolStages.Approve => (Approve, "Gate", null),
        PoolStages.MergeWait => (Merge, PoolBranch, null),
        PoolStages.Merging => (Merge, PoolBranch, null),
        _ when stage.StartsWith("review round ", StringComparison.Ordinal) => (Review, ReviewName, int.TryParse(stage["review round ".Length..], out var n) ? n : null),
        // A stage written with an old step name reads as the step it is now.
        _ when PipelineDisplaySteps.IdOf(stage) is { } id && DefaultChips.TryGetValue(id, out var chips) => (id, chips[0], null),
        _ => (null, stage, null),
    };

    /// <summary>"slice K of N: title" of a slot stage written by <see cref="PoolStages.Slice"/>, or null for any other stage.</summary>
    private static string? SliceOf(string? stage) =>
        stage is not null && stage.StartsWith(PoolStages.Build + ", slice ", StringComparison.Ordinal) ? stage[(PoolStages.Build.Length + 2)..] : null;

    /// <summary>The default chip a stored chip stands for: a conflict round is a fix round, every review verdict is the review, a passed gate is its checks.</summary>
    private static string Slot(string name, string implName) =>
        name == Conflicts || name.StartsWith(implName + " (", StringComparison.Ordinal) ? implName
        : name is NeedsFix or Approved or FixRound ? ReviewName
        : name == "Gate" ? Paths // a gate that is running, stopped or failed stands for all of its checks: only the draft pull request is still ahead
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
