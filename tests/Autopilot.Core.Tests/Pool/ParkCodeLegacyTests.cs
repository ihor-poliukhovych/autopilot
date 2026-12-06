using Autopilot.Core.Pool;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;

namespace Autopilot.Core.Tests;

/// <summary>
/// Task 744 is a pure refactor: a code picked from a reason must give the re-check result and the page wait code that
/// the text markers gave before codes existed. The legacy classifiers below are copies of the code on main before
/// task 744 (PoolParkedRecheck.Classify and PoolWaiting.OfParked); they live only in this test.
/// </summary>
public sealed class ParkCodeLegacyTests
{
    public static TheoryData<string> Reasons()
    {
        var data = new TheoryData<string>();
        foreach (var row in ParkCodeTests.Markers())
        {
            data.Add((string)row[0]!);
        }

        foreach (var extra in new[]
        {
            // A stay word next to the words that pick a page group.
            "It failed 3 time(s) and the retries are used up: reviewer says the migration is irreversible",
            "The task is still not ready after the master's answer. Triage says needs-human: dropping the column is irreversible.",
            "The task could not be triaged: a person decides this one.",
            ParkTexts.Blocked([new BlockedFile("a.cs")], "It failed 3 time(s) and the retries are used up: boom"),
            // Sites whose reason carries a message.
            "The task could not be made ready: the task is not ready: needs a question answered.",
            "The task could not be made ready: boom",
            "Interrupted by an unexpected error (InvalidOperationException): waiting for task 3",
            "Interrupted by an unexpected error (InvalidOperationException): boom",
            "Interrupted: a file or folder of the task is in use by another process (x). It can be tried again.",
            "The setup task must be merged first: it is waiting in the pool.",
            "The setup task must be merged first.",
            "Task 7 conflicts with what is already in integration/x. A person has to resolve it.",
        })
        {
            data.Add(extra);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public void A_row_without_a_code_reads_as_the_text_markers_read_it(string reason)
    {
        var code = ParkCodes.Infer(reason);
        var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, code is { } c ? ParkCodes.Name(c) : null);

        Assert.Equal(LegacyRecheck(reason), PoolParkedRecheck.Classify(parked, [], []));
        Assert.Equal(LegacyWaitCode(reason), PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public void The_free_text_sites_pick_a_code_that_gives_the_old_results(string reason)
    {
        // ForText falls back to a code of the site when no word decides; Interrupted and SetupRefused are never put back.
        foreach (var fallback in new[] { ParkCode.Interrupted, ParkCode.SetupRefused })
        {
            var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(ParkCodes.ForText(reason, fallback)));
            Assert.Equal(LegacyRecheck(reason), PoolParkedRecheck.Classify(parked, [], []));
            Assert.Equal(LegacyWaitCode(reason), PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
        }

        // The not-ready sites always write the words of a question.
        if (reason.Contains("needs-human", StringComparison.OrdinalIgnoreCase) || reason.Contains("not ready", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("could not be triaged", StringComparison.OrdinalIgnoreCase))
        {
            var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(ParkCodes.ForNotReadyText(reason)));
            Assert.Equal(LegacyRecheck(reason), PoolParkedRecheck.Classify(parked, [], []));
            Assert.Equal(LegacyWaitCode(reason), PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
        }

        // The used-up site writes a fresh used-up text, with the blocked files ahead of it or not.
        if (reason.Contains(ParkTexts.RetriesUsed, StringComparison.OrdinalIgnoreCase) && !reason.StartsWith(ParkTexts.StaysPrefix, StringComparison.Ordinal))
        {
            var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(ParkCodes.ForUsedUpText(reason)));
            Assert.Equal(LegacyRecheck(reason), PoolParkedRecheck.Classify(parked, [], []));
            Assert.Equal(LegacyWaitCode(reason), PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
        }
    }

    // ---------- the text markers as they were on main before task 744 ----------

    private static readonly string[] StayMarkers =
    [
        "did not decide", "irreversible", "always left to a person", "a person decides", "gave no answer",
        "defect in Autopilot", "retries are used up", "decisions in this run", ParkTexts.MasterStoppedMarker,
    ];

    private const string UsedUpMarker = "retries are used up";

    private static readonly string[] InfrastructureMarkers =
    [
        "creating worktree", "worktree add", "could not create the worktree", "could not set up the worktree",
        "worktree setup failed", "could not create work tree", "worktree is locked", "is already checked out",
        "in use by another process", "index.lock", ".lock': file exists", "git lock", "usage limit",
    ];

    private static readonly string[] NotReadyMarkers =
        ["not ready", "could not be triaged", "needs-human", "waiting", "waits for", "wait for", "depends on", "dependency"];

    private static PoolParkedRecheck.Cause? LegacyRecheck(string stored)
    {
        var reason = ParkTexts.Original(stored);
        if (MasterGuard.SafetyNet(reason, [], PoolCategories.All) is not null)
        {
            return null;
        }

        if (reason.StartsWith(ParkTexts.AlreadyDonePrefix, StringComparison.Ordinal)
            || reason.Contains("Triage says needs-human: Already done", StringComparison.OrdinalIgnoreCase))
        {
            return PoolParkedRecheck.Cause.AlreadyDone;
        }

        var usedUp = reason.Contains(UsedUpMarker, StringComparison.OrdinalIgnoreCase);
        if (StayMarkers.Any(m => !(usedUp && m == UsedUpMarker) && reason.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (usedUp)
        {
            return PoolParkedRecheck.Cause.UsedUpRetries;
        }

        if (InfrastructureErrors.Classify(reason) is not null || InfrastructureMarkers.Any(m => reason.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return PoolParkedRecheck.Cause.Infrastructure;
        }

        return NotReadyMarkers.Any(m => reason.Contains(m, StringComparison.OrdinalIgnoreCase)) ? PoolParkedRecheck.Cause.NotReady : null;
    }

    private static string LegacyWaitCode(string reason)
    {
        bool Has(string word) => reason.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (reason.StartsWith(ParkTexts.BlockedPrefix, StringComparison.Ordinal))
        {
            return PoolWaitCodes.BlockedFiles;
        }

        if (reason.StartsWith(ParkTexts.StaysPrefix, StringComparison.Ordinal))
        {
            return PoolWaitCodes.Parked;
        }

        if (reason.StartsWith(ParkTexts.AlreadyDonePrefix, StringComparison.Ordinal))
        {
            return PoolWaitCodes.AlreadyDone;
        }

        if (ParkCodes.DependencyOf(reason) is not null)
        {
            return PoolWaitCodes.DependencyFailed;
        }

        if (reason.StartsWith("The master already made", StringComparison.Ordinal))
        {
            return PoolWaitCodes.DecisionLimit;
        }

        if (reason.StartsWith("Waiting: the triage of this task is running", StringComparison.Ordinal))
        {
            return PoolWaitCodes.TriageElsewhere;
        }

        if (Has("retries are used up"))
        {
            return PoolWaitCodes.RetriesUsed;
        }

        if (Has("merge was undone") || Has("gate rejected"))
        {
            return PoolWaitCodes.GateFinding;
        }

        if (Has("dependency cycle"))
        {
            return PoolWaitCodes.DependencyCycle;
        }

        if (Has("answer given in Autopilot mode was undone"))
        {
            return PoolWaitCodes.AnswerUndone;
        }

        return Has("needs-human") || Has("not ready") || Has("could not be triaged") ? PoolWaitCodes.Question : PoolWaitCodes.Parked;
    }
}
