namespace Autopilot.Core.Pool;

/// <summary>A commit on the base branch, made after the failed run, that changed the file of a failed test.</summary>
public sealed record FixCommit(string Hash, string Subject);

/// <summary>
/// A test that failed for good in the last run (also on the rerun of D-029 and D-061), with the facts code found
/// about it. <paramref name="ChangedByTask"/> is true when the task's branch changed the test's file, and also when
/// that cannot be told. <paramref name="FlakyElsewhere"/> counts the runs of other tasks in which this test failed
/// and then passed alone.
/// </summary>
public sealed record FailedTestFact(string Name, bool ChangedByTask, IReadOnlyList<FixCommit> LaterCommits, int FlakyElsewhere)
{
    /// <summary>What the test run printed for the failure (the error message, without the stack trace), cut short.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>A file the task needs that the agents cannot write, or (with <paramref name="Delete"/>) cannot delete.</summary>
public sealed record BlockedFile(string Path, bool Delete = false)
{
    public override string ToString() => Delete ? "delete " + Path : Path;
}

/// <summary>What the run folder and git say about why a task failed. Collected by code, without a model.</summary>
/// <param name="HighRisk">The gate said the change touches a risk path.</param>
public sealed record ParkEvidence(
    IReadOnlyList<FailedTestFact> FailedTests,
    IReadOnlyList<string> ReviewFindings,
    IReadOnlyList<BlockedFile> Blocked,
    bool HighRisk)
{
    public static ParkEvidence Empty { get; } = new([], [], [], false);
}

/// <summary>The words of a <see cref="ParkReview"/> verdict.</summary>
public static class ParkVerdicts
{
    public const string BaseFixed = "base-fixed";
    public const string Unstable = "unstable";
    public const string Real = "real";
    public const string Person = "person";
}

/// <summary>What the pool master said about a task whose retries are used up.</summary>
/// <param name="Commit">For <c>base-fixed</c>: the commit that fixed the base.</param>
/// <param name="Cites">For <c>real</c>: the full name of a failed test, or "finding N" for the Nth reviewer finding.</param>
/// <param name="Notes">For <c>real</c>: what the extra attempt must do.</param>
/// <param name="Failure">The error of the master run when it could not run at all; null otherwise.</param>
public sealed record ParkReview(string Verdict, string? Commit, string? Cites, string Notes, string Reason, string? Failure = null);

public sealed record ParkReviewQuestion(string WorkItemId, string Title, string TaskText, string ParkReason, ParkEvidence Evidence);

/// <summary>What is needed to check a task triage calls already done.</summary>
/// <param name="Commit">The commit the proof checks; the master reads its code at this commit. Null: the project folder.</param>
public sealed record DoneQuestion(string WorkItemId, string Title, string TaskText, string TriageReason, IReadOnlyList<string> Criteria, string? Commit = null, string? CommitRef = null);

/// <summary>The master's proof of one acceptance criterion (counted from 1): the file and line that meet it and a test that shows it.</summary>
public sealed record DoneClaim(int Criterion, bool Met, string File, int Line, string Test, string Note);

public sealed record DoneCheck(IReadOnlyList<DoneClaim> Claims, string? Failure = null);

/// <summary>What code could confirm of the master's claims. <paramref name="Lines"/> is one line per criterion.</summary>
/// <param name="Read">The commit that was read, "origin/main at 1a2b3c4d"; null when none was found.</param>
public sealed record DoneProof(bool AllProven, IReadOnlyList<string> Lines, string? Read = null);

/// <summary>
/// Code that checks the master's review of a used-up task. The model suggests an extra attempt; it gets one only
/// when the facts code collected agree.
/// </summary>
public static class ParkReviewGuard
{
    /// <summary>Whether the extra attempt may be given. <c>Line</c> says why: it ends in the decision, or in the park reason.</summary>
    public sealed record Outcome(bool Retry, string Line);

    public static Outcome Check(ParkReview review, ParkEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(evidence);
        var reason = OneLine(review.Reason);
        var tests = evidence.FailedTests;
        switch (review.Verdict)
        {
            case ParkVerdicts.BaseFixed:
                if (tests.Count == 0)
                {
                    return Stay("The master says the base was fixed, but no failed test is known.");
                }

                if (tests.Any(t => t.ChangedByTask || t.LaterCommits.Count == 0))
                {
                    return Stay("The master says the base was fixed, but a failed test is the task's own or its file has no newer commit.");
                }

                var commit = review.Commit?.Trim() ?? string.Empty;
                var named = commit.Length < 7 ? null
                    : tests.SelectMany(t => t.LaterCommits).FirstOrDefault(c => c.Hash.StartsWith(commit, StringComparison.OrdinalIgnoreCase));
                return named is null
                    ? Stay("The master says the base was fixed, but the commit it names is not a newer fix of a failed test.")
                    : new Outcome(true, $"The base got a fix since the failure ({Short(named.Hash)} {named.Subject}). {reason}");

            case ParkVerdicts.Unstable:
                return tests.Count > 0 && tests.All(t => !t.ChangedByTask && t.FlakyElsewhere > 0)
                    ? new Outcome(true, $"The failed tests are unstable: each also failed and then passed in another run, and the task did not change them. {reason}")
                    : Stay("The master says the tests are unstable, but code cannot confirm it for every failed test.");

            case ParkVerdicts.Real:
                if (string.IsNullOrWhiteSpace(review.Notes) || !Cited(review.Cites, evidence))
                {
                    return Stay("The master gave no notes that name a failed test or a review finding.");
                }

                return new Outcome(true, $"A real failure with a concrete fix ({OneLine(review.Cites!)}). {reason}");

            default:
                return Stay(reason.Length > 0 ? reason : "The pool master left it to a person.");
        }

        static Outcome Stay(string line) => new(false, line);
    }

    private static bool Cited(string? cites, ParkEvidence evidence)
    {
        var text = cites?.Trim() ?? string.Empty;
        if (evidence.FailedTests.Any(t => string.Equals(t.Name, text, StringComparison.Ordinal)))
        {
            return true;
        }

        return text.StartsWith("finding ", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text["finding ".Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            && n >= 1 && n <= evidence.ReviewFindings.Count;
    }

    private static string Short(string hash) => hash.Length <= 8 ? hash : hash[..8];

    /// <summary>The first 300 characters of a text on one line.</summary>
    public static string OneLine(string text)
    {
        var line = (text ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return line.Length <= 300 ? line : line[..300] + "...";
    }
}

/// <summary>The words a park reason starts with when the re-check or the pool says something new about it.</summary>
public static class ParkTexts
{
    public const string BlockedPrefix = "Blocked: the agents cannot ";

    public const string StaysPrefix = "Stays for you: ";

    public const string AlreadyDonePrefix = "Triage says the work is already done";

    /// <summary>The words of a park after the last retry failed.</summary>
    public const string RetriesUsed = "the retries are used up";

    private const string OriginalMarker = " | Before: ";

    /// <summary>The plain sentence for files the agents cannot write or delete, ahead of the park reason it explains.</summary>
    public static string Blocked(IReadOnlyList<BlockedFile> files, string reason)
    {
        var write = files.Where(f => !f.Delete).Select(f => f.Path).ToList();
        var delete = files.Where(f => f.Delete).Select(f => f.Path).ToList();
        var what = new List<string>();
        if (write.Count > 0)
        {
            what.Add("write " + string.Join(", ", write));
        }

        if (delete.Count > 0)
        {
            what.Add("delete " + string.Join(", ", delete));
        }

        return $"{BlockedPrefix}{string.Join(" or ", what)}. Allow it in .autopilot/autopilot.json, or make that change yourself. No attempt can succeed before that."
            + OriginalMarker + Original(reason);
    }

    /// <summary>How a park starts when the master answered and triage still says needs-human (once, before the cap).</summary>
    public const string StillNotReadyPrefix = "The task is still not ready after the master's answer.";

    /// <summary>How a park starts when the master stopped answering a task its answers do not unblock.</summary>
    public const string MasterStoppedPrefix = "The pool master answered this task ";

    /// <summary>The words the re-check reads as "stays for a person" in <see cref="MasterStopped"/>.</summary>
    public const string MasterStoppedMarker = "does not answer it again";

    /// <summary>How many answers of the master may leave a task needs-human before the master stops answering it.</summary>
    public const int MaxMasterAnswers = 2;

    /// <summary>The park after <see cref="MaxMasterAnswers"/> answers that each left the task needs-human.</summary>
    public static string MasterStopped(int answers, string label, string triage) =>
        $"{MasterStoppedPrefix}{answers} times and triage still says {label}, so it {MasterStoppedMarker}: only a person can take the next step. Triage says: {triage}";

    /// <summary>
    /// The park when triage asks the same question again after the master answered it (ADR 0062). It starts like
    /// <see cref="MasterStopped"/>, so the re-check and the diagnosis read it the same way.
    /// </summary>
    public static string TriageAskedAgain(int answers, string triage) =>
        $"{MasterStoppedPrefix}{answers} {(answers == 1 ? "time" : "times")} and triage asked again after the answer: {triage} So it {MasterStoppedMarker}: only a person can take the next step.";

    /// <summary>
    /// The park of a dependent whose root was left for a person (task 746). It names the root first, which
    /// <see cref="ParkCodes.DependencyOf"/> reads back as the link, and the task in between when the root is not the
    /// task's own dependency.
    /// </summary>
    public static string DependencyFailed(string root, string? via) => via is null || string.Equals(via, root, StringComparison.Ordinal)
        ? $"It depends on a task that did not finish (task {root} was not completed and is left for a person)."
        : $"It depends on a task that did not finish (task {root} was not completed and is left for a person; task {via} waits for it).";

    public static string Stays(string line, string reason) => $"{StaysPrefix}{ParkReviewGuard.OneLine(line)}{OriginalMarker}{Original(reason)}";

    /// <summary>The park reason without what was put ahead of it, so a text is never stacked twice.</summary>
    public static string Original(string reason)
    {
        var at = reason.LastIndexOf(OriginalMarker, StringComparison.Ordinal);
        return at < 0 ? reason : reason[(at + OriginalMarker.Length)..];
    }
}
