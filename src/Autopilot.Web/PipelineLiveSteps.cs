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
    public const string SecondOpinion = "2nd opinion";

    /// <summary>The label of the implementer run right after a review round (#495): the fix that round asked for.</summary>
    public const string FixRound = "Fix round";

    // The checks of the Gate, one per rule family of docs/GATE.md (ADR 0158).
    public const string Builds = Autopilot.Core.Facts.GateCheckLog.Builds;
    public const string Tests = Autopilot.Core.Facts.GateCheckLog.Tests;
    public const string Scope = Autopilot.Core.Facts.GateCheckLog.Scope;
    public const string Security = Autopilot.Core.Facts.GateCheckLog.Security;
    public const string Evidence = Autopilot.Core.Facts.GateCheckLog.Evidence;

    /// <summary>
    /// With <c>publisher.draft</c> false the pull request chip reads "PR". Its name stays <see cref="DraftPr"/>, the key the steps
    /// are matched by.
    /// </summary>
    public static IReadOnlyList<PipelineStage> Worded(IReadOnlyList<PipelineStage> stages, bool draft) => draft
        ? stages
        : [.. stages.Select(stage => stage with { SubSteps = [.. stage.SubSteps.Select(c => Base(c.Name) == DraftPr ? c with { Label = c.Label ?? PlainPr } : c)] })];

    public const string PlainPr = "PR";
    public const string DraftPr = "Draft PR";
    public const string PrReview = "PR review";
    public const string ReviewGuide = "Review guide";
    public const string GateWait = "Waiting";
    public const string PoolBranch = "Pool branch";
    public const string Recheck = "Recheck";
    public const string MergedName = "Merged";

    /// <summary>A chip of a step the project or the executor does not run.</summary>
    public const string Off = "off";

    /// <summary>Who did a sub-step when no agent did: the harness's own code, or a person. An agent's is its model family.</summary>
    public const string ByCode = "code";
    public const string ByHuman = "human";

    /// <summary>The rules of docs/GATE.md behind each check of the Gate, for its hover text.</summary>
    public static readonly IReadOnlyDictionary<string, string> GateRules = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Builds] = "tests.build",
        [Tests] = "tests.pass, tests.count, tests.cut-off, tests.skips, tests.deleted",
        [Scope] = "scope.files, scope.source-lines, scope.binary, scope.task-paths, paths.allowed, paths.protected, paths.risk, paths.needs-person, paths.symlink, paths.submodule",
        [Security] = "security.secret, security.risky-dependency, security.controller-without-access-test, security.answered-hold",
        [Evidence] = "evidence.work-item, evidence.triage, evidence.self-review, evidence.review, evidence.test-change, generated.regenerate",
    };

    /// <summary>A sub-step with no stored run of its own, with what it says anyway: the rules of a gate check, the person of the PR review.</summary>
    public static PipelineSubStep Planned(string name, string state) => new(name, state)
    {
        Rules = GateRules.GetValueOrDefault(name),
        By = name == PrReview ? ByHuman : GateRules.ContainsKey(name) && state is DotState.Done or DotState.Current or DotState.Problem ? ByCode : null,
    };

    private const string Intake = PipelineDisplaySteps.Intake;
    private const string Build = PipelineDisplaySteps.Build;
    private const string Approve = PipelineDisplaySteps.Approve;
    private const string Merge = PipelineDisplaySteps.Merge;
    private const string Verify = PipelineDisplaySteps.Verify;

    /// <summary>
    /// The chips of a step before anything ran, by step id: the steps the project's pipeline runs, in order. Build is Red test, Fix, Green test
    /// when the task is test-first, else Code, then Review; Setup only with a setup command. The 2nd opinion shows only when it ran. Approve (the Gate)
    /// is the gate's checks, Security only in the full pipeline. Merge is Draft PR, PR review and Merged, or, when the pool merges, Pool branch,
    /// Recheck (full) and Merged.
    /// Verify's chips come from the labels (<see cref="VerifyChips"/>).
    /// </summary>
    public static IReadOnlyList<string> DefaultsOf(string stage, PipelineShape shape, bool byPool, bool? testFirstOverride = null)
    {
        // Test-first by the pipeline, unless the caller knows better (a Red test that was skipped).
        var testFirst = testFirstOverride ?? shape.Full;
        return stage switch
        {
            Intake => [],
            PipelineDisplaySteps.Spec => ["Spec"],
            Build => [.. (shape.Setup ? [Setup] : Array.Empty<string>()), .. testFirst ? new[] { RedTest, Fix, GreenTest } : [Code], ReviewName],
            Approve => [Builds, Tests, Scope, .. shape.Full ? new[] { Security } : [], Evidence],
            Merge => byPool ? [PoolBranch, .. shape.Full ? new[] { Recheck } : [], MergedName] : [DraftPr, PrReview, MergedName],
            _ => [],
        };
    }

    /// <summary>The chips of every step that has default ones, for a caller that does not know the project (every step, the simple pipeline, the pool merging).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> DefaultChips = new[] { Intake, PipelineDisplaySteps.Spec, Build, Approve, Merge }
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
    public static List<PipelineSubStep> VerifyChips(IReadOnlyList<string>? labels, bool due, PipelineShape? shape = null, IReadOnlyList<Autopilot.Core.Tasks.TaskHistoryEntry>? history = null)
    {
        shape ??= PipelineShape.Legacy;
        bool Has(string l) => (labels ?? []).Any(x => string.Equals(x.Trim(), l, StringComparison.OrdinalIgnoreCase));
        var prod = Has(PipelineSteps.VerifiedProd);
        var dev = Has(PipelineSteps.VerifiedDev) || prod;
        var names = PipelineDisplaySteps.Find(Verify)!.SubSteps;
        // Only the environments the project verifies get a chip; prod waits for dev only when dev is verified too.
        var chips = new List<PipelineSubStep>();
        // A failed project check (verify-failed:<env>) shows red until the environment is verified; WithVerifyFailures adds the output.
        bool Failed(string environment) => Has("verify-failed:" + environment);
        // ADR 0169: a deployed:<env> label (set by the deployed check) says "deployed" on that environment's chip until it is verified.
        // The note is "deployed <short commit>" and the time is when the deployed line was recorded (the commit is the entry's detail).
        (string? Note, string? Time) Deployed(string env, bool verified)
        {
            if (verified || !Has("deployed:" + env)) return (null, null);
            var entry = (history ?? []).Where(e => e.Kind == "deployed" && e.Summary.StartsWith($"Deployed on {env} ", StringComparison.Ordinal)).OrderBy(e => e.CreatedAt).LastOrDefault();
            if (entry is null) return ("deployed", null);
            var commit = entry.Detail ?? string.Empty;
            var note = commit.Length == 0 ? "deployed" : "deployed " + commit[..Math.Min(7, commit.Length)];
            return (note, entry.CreatedAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }

        var devDeployed = Deployed("dev", dev);
        var prodDeployed = Deployed("prod", prod);
        if (shape.Dev) chips.Add(new PipelineSubStep(names[0].Name, dev ? DotState.Done : Failed("dev") ? DotState.Problem : due ? DotState.Current : DotState.Pending, Time: devDeployed.Time, Note: devDeployed.Note));
        if (shape.Prod) chips.Add(new PipelineSubStep(names[1].Name, prod ? DotState.Done : Failed("prod") ? DotState.Problem : due && (dev || !shape.Dev) ? DotState.Current : DotState.Pending, Time: prodDeployed.Time, Note: prodDeployed.Note));
        return chips;
    }

    /// <summary>Puts the end of the failed check's output (by environment, "dev" or "prod") on the red Verify chip of that environment.</summary>
    public static IReadOnlyList<PipelineStage> WithVerifyFailures(IReadOnlyList<PipelineStage> stages, IReadOnlyDictionary<string, string> failures) =>
        [.. stages.Select(s => s.Id != Verify ? s : s with
        {
            SubSteps = [.. s.SubSteps.Select(c => c.State == DotState.Problem && failures.TryGetValue(c.Name.ToLowerInvariant(), out var text) ? c with { Note = text } : c)],
        })];

    /// <summary>
    /// One entry per step that can have chips. A step's state is "current" when one of its chips is current, and
    /// null otherwise (the card's dot state stays). A running stored step is current; so is the slot's stage when no
    /// stored step runs (an older pool stores none), and "waiting to merge", which has no stored step. Verify is only
    /// listed when <paramref name="labels"/> are given: its two chips read the verified labels, and the card holds them.
    /// </summary>
    public static IReadOnlyList<PipelineStage> StagesOf(IReadOnlyList<AgentRunRecord> runs, PoolSlot? slot, IReadOnlyList<string>? labels = null, bool verifyDue = false, PipelineShape? shape = null, bool byPool = false, bool? specApplies = null,
        IReadOnlyDictionary<string, Autopilot.Core.Facts.GateCheckResult>? gateChecks = null, IReadOnlySet<string>? gateRunning = null, IReadOnlyList<Autopilot.Core.Tasks.TaskHistoryEntry>? history = null)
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

        // The chips of the last attempt of a step. Build and Approve know the number, so a step an earlier attempt
        // reached but the last one has not yet is empty here, not a copy of the old chips.
        List<PipelineSubStep> Latest(string stage)
        {
            var list = LastAttempt(chips[stage]);
            return AttemptAware(stage) ? list.Where(c => (c.Attempt ?? AttemptOf(c.Name)) >= Math.Max(1, attempt)).ToList() : list;
        }

        // A pool merge shows the Pool branch chip; a task nobody merged by pool has only Merged.
        byPool |= ordered.Any(r => r.Role == AgentRunRoles.Merge) || live is PoolStages.MergeWait or PoolStages.Merging;
        var round = 1;

        for (var at = 0; at < ordered.Count; at++)
        {
            var run = ordered[at];
            var stage = StageOf(run.Role) ?? previous ?? Intake;
            previous = stage;
            // A review round that was followed by another implementer round of the same pipeline run asked for a fix.
            var needsFix = run.Role == AgentRunRoles.Reviewer && ordered.Skip(at + 1).Any(r => r.Role == AgentRunRoles.Builder && r.PipelineRunId == run.PipelineRunId);
            var chip = Chip(run, implName);
            // An implementer run right after a review round of the same pipeline run and attempt is the fix that round asked for.
            if (run.Role == AgentRunRoles.Builder && PreviousOfRun(ordered, at) is { Role: AgentRunRoles.Reviewer })
            {
                chip = chip with { Label = FixRound };
            }

            // A run with no stored round is numbered by its place among the same role's runs of its pipeline run.
            round = run.Role is AgentRunRoles.Builder or AgentRunRoles.Reviewer
                ? run.Round ?? ordered.Take(at).Count(r => r.Role == run.Role && r.PipelineRunId == run.PipelineRunId) + 1
                : run.Role == AgentRunRoles.RedTest ? 1 : round;
            chip = chip with { Round = stage == Build ? round : null };
            if (run.Role == AgentRunRoles.Reviewer)
            {
                chip = WithVerdict(chip, run, needsFix);
            }

            if (AttemptAware(stage))
            {
                // Approve chips carry the number too, so a failure of an earlier attempt is not read as the last one's.
                var next = (run.PipelineRunId, run.Attempt ?? 1);
                if (key is null || key.Value != next)
                {
                    attempt++;
                    key = next;
                }

                chip = chip with { Attempt = attempt };
            }

            // A gate that passed is its checks: Compile, Tests, Security (full only), Size and Paths all passed.
            if (run.Role == AgentRunRoles.Approve && chip.State == DotState.Done)
            {
                var checks = DefaultsOf(Approve, shape, byPool);
                chips[stage].AddRange(checks.Select((n, k) => k == 0 ? chip with { Name = n, Rules = GateRules[n] } : Planned(n, DotState.Done) with { Attempt = chip.Attempt }));
                continue;
            }

            // Full (ADR 0152): the pool's merge builds and tests the merge result before it keeps it, so its stored step is
            // Pool branch and Recheck. A merge that was kept passed both; one the check after it undid merged but failed Recheck.
            if (run.Role == AgentRunRoles.Merge && shape.Full && !run.Running && !run.Stopped && !hasRecheckRun)
            {
                if (chip.State == DotState.Done)
                {
                    chips[stage].AddRange([chip, new PipelineSubStep(Recheck, DotState.Done) { By = ByCode }]);
                    continue;
                }

                if (chip.State == DotState.Problem && run.Error?.StartsWith(Autopilot.Core.Pool.IntegrationService.VerifyFailedPrefix, StringComparison.Ordinal) == true)
                {
                    chips[stage].AddRange([chip with { State = DotState.Done }, new PipelineSubStep(Recheck, DotState.Problem, chip.Time, null, chip.Seconds) { Hint = run.Error, By = ByCode }]);
                    continue;
                }
            }

            // Task 565: the running implementer round of a slice plan names its slice.
            chips[stage].Add(slice is not null && run.Running && run.Role == AgentRunRoles.Builder ? chip with { Name = $"{chip.Name} ({slice})" } : chip);
        }

        // The slot lags behind a merge that has just ended: it says "merging" while the stored merge and check are done and the pool
        // still records the result. "Merged" is the part that runs then, so Merge stays current and never falls back to not started
        // (#493). A run that ended before the slot entered "merging" is an earlier merge.
        // A pool run that began after the last stored step ended is a retry (#535): its steps have stored nothing yet, so its first
        // attempt is a new one, and the chips of the run before stay as the earlier attempt instead of being taken for this run's.
        if (live is not null && slot is { } began && ordered.Count > 0 && ordered.All(r => !r.Running && r.EndedAt is { } e && e < began.Since))
        {
            attempt++;
            key = null;
        }

        // A chip of the attempt that runs now; the other steps keep every chip.
        bool Mine(string stage, PipelineSubStep c) => !AttemptAware(stage) || (c.Attempt ?? AttemptOf(c.Name)) >= Math.Max(1, attempt);

        var mergedAt = live == PoolStages.Merging && ordered.LastOrDefault(r => r.Role is AgentRunRoles.Merge or AgentRunRoles.Recheck) is { Running: false, Succeeded: true, EndedAt: { } ended }
            && ended >= (slot!.StageSince ?? slot.Since) ? ended : (DateTimeOffset?)null;
        (string? Stage, string Name, int? Round) slotChip = mergedAt is not null ? (Merge, MergedName, null) : live is null ? default : SlotChip(live, implName);
        if (live is not null && (mergedAt is not null || live == PoolStages.MergeWait || !ordered.Any(r => r.Running)) && slotChip is ({ } liveStage, var name, var liveRound))
        {
            // The pool is past every stage before the live one.
            foreach (var earlier in DefaultStages.TakeWhile(k => k != liveStage).Where(k => chips[k].Count == 0))
            {
                // Triage has no chip of its own to show: a hidden one makes the step passed.
                chips[earlier].AddRange((earlier == Intake ? ["Triage"] : DefaultsOf(earlier, shape, byPool, testFirst)).Select(n => Planned(n, DotState.Done)));
            }

            var list = chips[liveStage];
            // The slot says "build" for the whole step: of a test-first Build, the first part with no run yet is the one that runs.
            // When every part has run, the slot means a fix round, which is the implementer's.
            if (testFirst && name == implName && liveStage == Build)
            {
                name = new[] { RedTest, implName, GreenTest }.FirstOrDefault(part => !list.Any(c => Mine(liveStage, c) && Base(c.Name) == part)) ?? implName;
            }

            if (!list.Any(c => Mine(liveStage, c)))
            {
                var defaults = DefaultsOf(liveStage, shape, byPool, testFirst).ToList();
                var at = defaults.IndexOf(name.StartsWith(implName + " (", StringComparison.Ordinal) ? implName : name);
                var before = at >= 0 ? defaults.Take(at) : [];
                list.AddRange(before.Select(n => Planned(n, DotState.Done) with { Attempt = AttemptFor(liveStage) }));
            }

            // The slot says the step runs again (the green test after a fix): its chip of the same round is that step, not a second one (#488).
            // A round is what follows a review: an implementer that runs right after one is that round's fix, not the first fix again.
            var liveAttempt = AttemptFor(liveStage);
            var lastReview = list.FindLastIndex(c => Mine(liveStage, c) && Base(c.Name) == ReviewName);
            var isFixRound = name == implName && lastReview >= 0 && !list.Skip(lastReview + 1).Any(c => Base(c.Name) == implName);
            for (var k = list.Count - 1; k >= 0; k--)
            {
                var c = list[k];
                var sameRound = name == ReviewName ? liveRound is null || c.Round == liveRound : lastReview < 0 || k > lastReview;
                if (sameRound && Base(c.Name) == name && (c.Attempt ?? AttemptOf(c.Name)) == (liveAttempt ?? AttemptOf(c.Name)))
                {
                    list.RemoveAt(k);
                }
            }

            list.Add(new PipelineSubStep(name, DotState.Current, null, mergedAt ?? slot!.StageSince ?? slot.Since)
            {
                Attempt = liveAttempt, Round = liveRound, Label = isFixRound ? FixRound : null, Rules = GateRules.GetValueOrDefault(name),
            });
        }

        var gateLive = chips[Approve].Any(c => Base(c.Name) == "Gate" && c.State == DotState.Current);
        var fixRunningNow = ordered.Any(r => r.Running && r.Role is not (AgentRunRoles.Approve or AgentRunRoles.ApproveWait));
        ShowGateChecks(chips[Approve], [.. DefaultsOf(Approve, shape, byPool)], gateChecks, gateRunning, fixRunningNow);

        // What comes next stays pending, so the person sees the rest of the way. The pending chips belong to the last attempt:
        // a new attempt starts again at the first Build chip, so the chips of an earlier attempt do not count here.
        // A pending Build chip belongs to the latest round of the Build chips so far.
        int? PendingRound(string stage) => stage == Build ? Math.Max(1, chips[Build].Select(c => c.Round ?? 1).DefaultIfEmpty(1).Max()) : null;

        foreach (var stage in DefaultStages)
        {
            var defaults = DefaultsOf(stage, shape, byPool, testFirst).ToList();
            var list = Latest(stage);
            var names = list.Select(c => Base(c.Name)).ToHashSet(StringComparer.Ordinal);
            var reached = list.Count == 0 ? -1 : list.Max(c => defaults.IndexOf(Slot(Base(c.Name), implName)));
            chips[stage].AddRange(defaults.Skip(reached + 1).Where(n => !names.Contains(n))
                .Select(n => Planned(n, DotState.Pending) with { Attempt = AttemptFor(stage), Round = PendingRound(stage) }));
        }

        GroupRounds(chips[Build]);

        // A publish that ran again keeps one chip, the latest, as Triage does.
        foreach (var once in new[] { DraftPr, ReviewGuide })
        {
            var latest = chips[Merge].FindLast(c => Base(c.Name) == once);
            chips[Merge].RemoveAll(c => Base(c.Name) == once && !ReferenceEquals(c, latest));
        }

        chips[Verify].AddRange(VerifyChips(labels, verifyDue, shape, history));

        // A task triaged again keeps one Triage chip, the latest one: the earlier triages stay in the log.
        var triageChips = chips[Intake];
        var lastTriage = triageChips.FindLast(c => c.Name == "Triage");
        triageChips.RemoveAll(c => c.Name == "Triage" && !ReferenceEquals(c, lastTriage));

        // Spec is one sub-step: the run that did something, else (nothing ran) the pending default.
        var specChips = chips[PipelineDisplaySteps.Spec];
        var specRan = specChips.Any(c => c.State != Off && c.State != DotState.Pending);
        if (specRan) specChips.RemoveAll(c => c.State is Off or DotState.Pending);
        specChips.RemoveRange(Math.Min(1, specChips.Count), Math.Max(0, specChips.Count - 1));
        specApplies ??= true;
        var showSpec = shape.Spec && (specRan || specApplies == true && !runs.Any(r => r.Role == AgentRunRoles.Spec));

        // A step of Build or Approve that failed and was not run again successfully (the latest chip of that name is a
        // problem) makes that step the problem step and keeps Merge pending: the work never reached the merge (task 626, owner 2 Dec).
        // Each step reads its own chips. Only the last attempt counts: an earlier attempt's failure was followed by a new one.
        // A timed-out gate is paused, not a problem.
        bool Failed(string stage) => !chips[stage].Any(c => c.State == DotState.Current)
            && Latest(stage).GroupBy(c => Base(c.Name)).Any(g => g.Last().State == DotState.Problem);
        var anyProblem = new[] { Build, Approve }.Any(Failed);

        // The furthest step that has started. A step before it that did not fail is passed, whatever the card's dot still says (#488):
        // the card keeps Build current for as long as the run is active.
        var order = DefaultStages.ToList();
        var furthest = order.FindLastIndex(k => Latest(k).Any(c => c.State is DotState.Current or DotState.Done or DotState.Problem or DotState.Paused or DotState.Stopped));
        bool Passed(string stage) => order.IndexOf(stage) is var i && i >= 0 && i < furthest
            && Latest(stage).Any(c => c.State == DotState.Done) && !Latest(stage).Any(c => c.State == DotState.Paused) && !Failed(stage);

        string? StateFor(string stage) =>
            chips[stage].Any(c => c.State == DotState.Current) ? DotState.Current
            // The gate runs, and none of its checks does just now (the base is built and tested between the branch's checks): it is still the current step.
            : stage == Approve && gateLive && !fixRunningNow ? DotState.Current
            : stage is Build or Approve && Failed(stage) ? DotState.Problem
            : Latest(stage).LastOrDefault(c => c.State != DotState.Pending)?.State == DotState.Stopped ? DotState.Stopped
            : stage == PipelineDisplaySteps.Spec && specRan && chips[stage].All(c => c.State == DotState.Done) ? DotState.Done
            : stage == Merge && anyProblem ? DotState.Pending
            // The draft is published and its record is not written yet: Merge has begun, so it stays current and never steps back to pending (#535).
            : stage == Merge && chips[stage].Any(c => Base(c.Name) == DraftPr && c.State == DotState.Done) && chips[stage].Any(c => c.State is DotState.Pending or DotState.Waiting) ? DotState.Current
            : Passed(stage) ? DotState.Done
            : null;

        // Verify reads the labels, which the caller must give; without them the card's own chips stay. A project that verifies nothing has no Verify,
        // and Spec is listed only when the project has it.
        return ChipStages.Where(s => (s != Verify || (labels is not null && shape.HasVerify)) && (s != PipelineDisplaySteps.Spec || showSpec))
            .Select(s => s == Intake
                // Triage has no sub-step: the step itself says who did it, from the latest triage run (ADR 0167).
                ? new PipelineStage(PipelineDisplaySteps.NameOf(s)!, StateFor(s), [], s) with { By = lastTriage?.By, Model = lastTriage?.Model, RunFailed = lastTriage?.State == DotState.Problem }
                : new PipelineStage(PipelineDisplaySteps.NameOf(s)!, StateFor(s), chips[s], s)).ToList();
    }

    /// <summary>
    /// A review that ran more than once in an attempt is grouped by round (ADR 0158): each review chip and what follows it up to
    /// the next one, the fix round with it. One round has no group, and the 2nd opinion and what has not run stand outside.
    /// </summary>
    private static void GroupRounds(List<PipelineSubStep> list)
    {
        var grouped = list.Where(c => Base(c.Name) == ReviewName && c.State != DotState.Pending)
            .GroupBy(c => c.Attempt).Where(g => g.Select(c => c.Round).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        int? round = null, attempt = null;
        for (var at = 0; at < list.Count; at++)
        {
            var chip = list[at];
            if (chip.Attempt != attempt)
            {
                (attempt, round) = (chip.Attempt, null);
            }

            var review = Base(chip.Name) == ReviewName;
            if (chip.State == DotState.Pending || Base(chip.Name) == SecondOpinion)
            {
                round = null;
            }
            else if (review && grouped.Contains(chip.Attempt))
            {
                round = chip.Round;
            }

            if (round is null)
            {
                continue;
            }

            // Inside a group the head already says the verdict: the chip keeps only the count of findings.
            var label = chip.Label;
            if (review && label is not null)
            {
                var comma = label.IndexOf(", ", StringComparison.Ordinal);
                label = comma < 0 ? null : $"{ReviewName}: {label[(comma + 2)..]}";
            }

            list[at] = chip with { Group = round, Label = label };
        }
    }

    /// <summary>
    /// A gate that runs shows its checks instead of one "Gate" row (#488): a check the gate has reported is passed or failed, a
    /// check that started and has no result is the one running, the rest wait. A gate that failed shows the same rows when a check of theirs failed;
    /// a rejection for another reason keeps the "Gate" row with its note. A failed check names the rule that failed.
    /// </summary>
    private static void ShowGateChecks(List<PipelineSubStep> list, List<string> checks, IReadOnlyDictionary<string, Autopilot.Core.Facts.GateCheckResult>? reported, IReadOnlySet<string>? started, bool fixRunning)
    {
        var at = list.FindLastIndex(c => Base(c.Name) == "Gate");
        if (at < 0)
        {
            return;
        }

        var gate = list[at];
        Autopilot.Core.Facts.GateCheckResult? Of(string check) => reported?.GetValueOrDefault(check);
        var running = gate.State == DotState.Current;
        if (!running && !(gate.State == DotState.Problem && checks.Any(c => Of(c)?.Passed == false)))
        {
            return;
        }

        // The checks write a line as each starts and ends (#582): with start lines, only a started check with no result runs and
        // the others wait. A file with none (an older build) has the first check with no result run, as it did.
        bool Runs(string check) => started is null ? check == checks.FirstOrDefault(c => Of(c) is null) : Of(check) is null && started.Contains(check);
        var firstFailed = checks.FirstOrDefault(c => Of(c)?.Passed == false);
        list.RemoveAt(at);
        list.InsertRange(at, checks.Select(check =>
        {
            var result = Of(check);
            var state = result is not null ? result.Passed ? DotState.Done : DotState.Problem : running && !fixRunning && Runs(check) ? DotState.Current : DotState.Pending;
            var rules = result is { Passed: false, FailedRules.Count: > 0 } ? result.FailedRules : null;
            var chip = Planned(check, state) with
            {
                Since = state == DotState.Current ? gate.Since : null,
                Attempt = gate.Attempt,
                Label = rules is null ? null : $"{check}: {rules[0]}{(rules.Count > 1 ? $" +{rules.Count - 1}" : string.Empty)}",
            };
            return !running && check == firstFailed ? chip with { Note = gate.Note, Hint = gate.Hint, Time = gate.Time, Seconds = gate.Seconds } : chip;
        }));
    }

    /// <summary>
    /// The draft pull request of a single-task run on the Merge step (#495): the "Draft PR" chip reads "PR 5656" and links to it,
    /// "PR review" waits for a person, and both it and "Merged" are done once the tracker says the pull request was completed.
    /// One that was abandoned (closed without a merge) makes "Merged" a problem. <paramref name="status"/> is the tracker's word
    /// (<see cref="DraftMerges"/>), null when it is unknown. No address: the stages stay as they are.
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
        var merged = status == DraftMerges.Completed;
        var closed = status == DraftMerges.Abandoned;
        var checking = status == DraftMerges.Checking;
        return [.. Worded(stages, draft).Select(stage =>
        {
            if (stage.Id != Merge)
            {
                return stage;
            }

            var chips = stage.SubSteps.ToList();
            var at = chips.FindIndex(c => Base(c.Name) == DraftPr);
            var pull = new PipelineSubStep(DraftPr, DotState.Done) { Label = label, Href = pullRequest, Hint = closed ? "closed without a merge" : merged ? "merged" : checking ? "reading its status on the tracker" : "waits for a person to merge it", Note = checking ? "checking…" : null };
            if (at < 0)
            {
                chips.Insert(0, pull);
            }
            else
            {
                chips[at] = pull;
            }

            chips = [.. chips.Select(c => Base(c.Name) switch
            {
                PrReview when !closed => c with { State = merged ? DotState.Done : DotState.Waiting },
                MergedName when merged => c with { State = DotState.Done, Href = pullRequest },
                MergedName when closed => c with { State = DotState.Problem, Note = "closed without a merge", Hint = $"The {(draft ? "draft " : string.Empty)}pull request was abandoned on the tracker: closed without a merge" },
                _ => c,
            })];
            // With the address known, the card's own dot says whether the draft waits: the record-not-written-yet Current of StagesOf is not needed.
            var held = stage.State == DotState.Current && !stage.SubSteps.Any(c => c.State == DotState.Current) ? null : stage.State;
            return stage with { SubSteps = chips, State = merged ? DotState.Done : closed ? DotState.Problem : held };
        })];
    }

    /// <summary>
    /// Task 1134: a draft the local publisher made is a local branch, not a pull request. The "Draft PR" chip says where it went:
    /// "local branch autopilot/N, not pushed" (note and hint). Stages without that chip stay as they are.
    /// </summary>
    public static IReadOnlyList<PipelineStage> WithLocalDraft(IReadOnlyList<PipelineStage> stages, string branch)
    {
        var text = Autopilot.Core.PullRequests.LocalPublisherWarning.NotPushed(branch);
        return [.. stages.Select(stage => stage.Id != Merge ? stage : stage with
        {
            SubSteps = [.. stage.SubSteps.Select(c => Base(c.Name) == DraftPr ? c with { Note = text, Hint = text } : c)],
        })];
    }

    /// <summary>True when a chip is current: the panel then refreshes by itself.</summary>
    public static bool IsLive(IReadOnlyList<PipelineStage> stages) => stages.Any(s => s.SubSteps.Any(c => c.State == DotState.Current) || s.Id is Intake or Approve && s.State == DotState.Current);

    /// <summary>The step id of a stored role (triage: intake, implementer and reviewer: build, gate: approve); null for one without a step.</summary>
    public static string? StageOfRole(string role) => StageOf(role);

    /// <summary>The steps whose chips are counted in attempts: a new attempt starts again at Build.</summary>
    private static bool AttemptAware(string stage) => stage is Build or Approve;

    /// <summary>The role map lives in Core: <see cref="PipelineDisplaySteps.IdOf"/> reads a role name like any stored stage name.</summary>
    private static string? StageOf(string role) => PipelineDisplaySteps.IdOf(role);

    private static PipelineSubStep Chip(AgentRunRecord run, string implName)
    {
        var name = run.Role switch
        {
            AgentRunRoles.Triage => "Triage",
            AgentRunRoles.Spec => "Spec",
            AgentRunRoles.Setup => Setup,
            AgentRunRoles.RedTest => RedTest,
            AgentRunRoles.Builder => implName,
            AgentRunRoles.GreenTest => GreenTest,
            AgentRunRoles.Reviewer => ReviewName,
            AgentRunRoles.ReviewGuide => ReviewGuide,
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
        var state = run.Running ? DotState.Current : run.Stopped ? DotState.Stopped : run.Skipped ? Off : run.Succeeded == true ? DotState.Done
            : run.StoppedByUsageLimit || timedOut ? DotState.Paused : DotState.Problem;
        string? note = timedOut ? GateTimedOutNote : null, hint = null;
        if (run.Role == AgentRunRoles.Approve && !run.Running && !run.Stopped && !timedOut)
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
            By = run.Skipped ? null : ByOf(run),
            Rules = GateRules.GetValueOrDefault(name),
            RunId = run.Id,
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

    /// <summary>
    /// Who did a stored step: the family of the model the run recorded ("opus", "sonnet"; another model by its own id), or code for a
    /// step of the harness. Null for an agent run with no stored model, and for publishing and waiting, which nobody "did".
    /// </summary>
    private static string? ByOf(AgentRunRecord run)
    {
        if (run.Role is AgentRunRoles.DraftPr or AgentRunRoles.ApproveWait)
        {
            return null;
        }

        if (AgentRunRoles.IsHarnessStep(run.Role))
        {
            return ByCode;
        }

        return string.IsNullOrWhiteSpace(run.Model) ? null
            : new[] { "opus", "sonnet", "haiku", "fable" }.FirstOrDefault(f => run.Model.Contains(f, StringComparison.OrdinalIgnoreCase)) ?? run.Model;
    }

    /// <summary>
    /// What a review round found (#495, ADR 0158): its verdict, and a chip that says more than "Review" only when it asked for changes.
    /// The verdict and the count are the ones the pipeline stored on the reviewer step (<see cref="ReviewerOutcomes"/>); a step stored
    /// before that says only what followed it (another implementer round: changes asked). A round that runs or failed has no verdict.
    /// </summary>
    private static PipelineSubStep WithVerdict(PipelineSubStep chip, AgentRunRecord run, bool needsFix)
    {
        if (run.Running || run.Succeeded != true)
        {
            return chip;
        }

        var found = RoundCount(run.Details) is { } n and > 0 ? ReviewerOutcomes.Details(n) : null;
        var asked = run.Outcome == ReviewerOutcomes.ChangesAsked || (run.Outcome != ReviewerOutcomes.Approved && needsFix);
        return chip with
        {
            Verdict = asked ? "Changes asked" : "Approved",
            Label = asked ? $"{ReviewName}: changes asked{(found is null ? string.Empty : ", " + found)}" : null,
            Hint = asked || found is null ? chip.Hint : $"approved, {found}",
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
        PoolStages.Triage => (Intake, "Triage", null),
        PoolStages.Spec => (PipelineDisplaySteps.Spec, "Spec", null),
        PoolStages.Build => (Build, implName, 1),
        _ when SliceOf(stage) is { } slice => (Build, implName + " (" + slice + ")", 1),
        PoolStages.Approve => (Approve, "Gate", null),
        PoolStages.MergeWait => (Merge, PoolBranch, null),
        PoolStages.Merging => (Merge, PoolBranch, null),
        _ when stage.StartsWith("review round ", StringComparison.Ordinal) => (Build, ReviewName, int.TryParse(stage["review round ".Length..], out var n) ? n : null),
        // A stage written with an old step name reads as the step it is now.
        _ when PipelineDisplaySteps.IdOf(stage) is Intake => (Intake, "Triage", null),
        _ when PipelineDisplaySteps.IdOf(stage) is { } id && DefaultChips.TryGetValue(id, out var chips) && chips.Length > 0 => (id, chips[0], null),
        _ => (null, stage, null),
    };

    /// <summary>"slice K of N: title" of a slot stage written by <see cref="PoolStages.Slice"/>, or null for any other stage.</summary>
    private static string? SliceOf(string? stage) =>
        stage is not null && stage.StartsWith(PoolStages.Build + ", slice ", StringComparison.Ordinal) ? stage[(PoolStages.Build.Length + 2)..] : null;

    /// <summary>The default chip a stored chip stands for: a conflict round is a fix round, the 2nd opinion comes with the review, a passed gate is its checks.</summary>
    private static string Slot(string name, string implName) =>
        name == Conflicts || name.StartsWith(implName + " (", StringComparison.Ordinal) ? implName
        : name == SecondOpinion ? ReviewName
        : name == "Gate" ? Evidence // a gate that is running, stopped or failed stands for all of its checks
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
