using Autopilot.Core.Evals;

namespace Autopilot.Core.Pool;

/// <summary>The kind of a park. Stored in <c>pool_parked.code</c>; the reason text is for display only.</summary>
public enum ParkCode
{
    /// <summary>The research agent failed: no worktree, gate or merge happened, a person looks at it.</summary>
    ResearchFailed,

    /// <summary>
    /// It depends on a task that did not finish and is left for a person. The reason names that root task
    /// first (<see cref="ParkCodes.DependencyOf"/>); the re-check puts the task back by code when the root merges.
    /// </summary>
    DependencyParked,

    /// <summary>The tasks wait for each other and none can start.</summary>
    DependencyCycle,

    /// <summary>The project's setup task must be merged first.</summary>
    SetupRefused,

    /// <summary>Triage says the task is not ready, or it could not be triaged, or its question cannot be answered.</summary>
    NotReady,

    /// <summary>The reason only says the task waits (waiting, depends on, a dependency): the re-check puts it back as not ready, the page shows it as parked.</summary>
    Waiting,

    /// <summary>The task could not be made ready after its stored triage changed.</summary>
    NotMadeReady,

    /// <summary>
    /// The text changed after the triage and the pool could not triage it again: the daily cap
    /// <c>triage.autoRetriageMax</c> is reached or the new triage gave no result. A person triages it by hand.
    /// </summary>
    StaleTriage,

    /// <summary>The master answered as often as it may and triage still asks.</summary>
    MasterStopped,

    /// <summary>A person decides: a category that is always left to a person, a safety-net hit, or a master that did not decide.</summary>
    AlwaysHuman,

    /// <summary>
    /// The master reached its decision limit for the run. Only an older build wrote it: the limit now holds the task in
    /// the queue, and the pool puts such a park back at its start.
    /// </summary>
    DecisionLimit,

    /// <summary>Another process triages the task right now.</summary>
    TriageElsewhere,

    /// <summary>Triage says the work is already done; the re-check verifies it.</summary>
    AlreadyDone,

    /// <summary>The "already done" reason an older build wrote inside a needs-human text: the re-check verifies it, the page shows it as a question.</summary>
    AlreadyDoneLegacy,

    /// <summary>The last retry failed.</summary>
    RetriesUsedUp,

    /// <summary>The last retry failed and the failure text carries a word that keeps the task for a person: the page shows it as used up, the re-check never puts it back.</summary>
    RetriesUsedUpStays,

    /// <summary>The pool master suspects a defect in Autopilot.</summary>
    Defect,

    /// <summary>The merge into the integration branch was undone or rejected.</summary>
    MergeUndone,

    /// <summary>
    /// A worktree setup error, a held lock or a usage limit: not the task's fault. A held file or git lock is tried again
    /// with pauses first; the re-check puts the task back after each such park.
    /// </summary>
    TransientLock,

    /// <summary>An unexpected error of one task; the pool went on.</summary>
    Interrupted,

    /// <summary>The retries are used up and the agents cannot write a file the task needs: the page names the files.</summary>
    BlockedFiles,

    /// <summary>Like <see cref="BlockedFiles"/>, but the failure text behind it carries a word that keeps the task for a person: the re-check never puts it back.</summary>
    BlockedFilesStays,

    /// <summary>The re-check looked at a used-up task and it stays for a person.</summary>
    StaysForYou,

    /// <summary>A person undid the answer the master gave in Autopilot mode, so a person answers the question.</summary>
    AnswerUndone,

    /// <summary>A not-ready park whose text carries a word that keeps the task for a person (irreversible, a person decides, ...): shown as a question, never put back by the re-check.</summary>
    NotReadyStays,

    /// <summary>A merge-undone park whose text also carries an infrastructure word: the re-check puts it back once, as it did before codes.</summary>
    MergeUndoneInfrastructure,

    /// <summary>A merge-undone park whose text also carries a not-ready word: the re-check puts it back, as it did before codes.</summary>
    MergeUndoneNotReady,

    /// <summary>
    /// The pool master (or triage) failed without an answer, was asked again, and the pool paused for it as often as it may
    /// for one task. Not the task's fault: the re-check puts it back after each such park.
    /// </summary>
    HelperFailed,

    /// <summary>
    /// The self-check wrote a task signal with the verdict "problem" and the pool master stopped the task's run for a
    /// person (ADR 0054). The re-check never puts it back: a person does, or undoes the master's decision.
    /// </summary>
    SignalParked,

    /// <summary>
    /// The task's budget is used up and its final outcome is to leave it to a person: the master chose so, or
    /// could not choose, or had chosen once before. The re-check never puts it back.
    /// </summary>
    Budget,

    /// <summary>
    /// The task's budget is used up and the master could not be asked yet (its decision window or the run budget is
    /// full). The re-check asks the master for the final outcome when there is room; it never puts the task back as it is.
    /// </summary>
    BudgetPending,

    /// <summary>The task's budget is used up and the master split it into subtasks, which are in the pool. The task waits for them.</summary>
    BudgetSplit,

    /// <summary>
    /// The gate passed and the change is published, but the integration branch is checked out in a person's folder
    /// (ADR 0051). Not the task's fault: the re-check puts it back after each such park, and the next pass only merges.
    /// </summary>
    MergeWaiting,

    /// <summary>
    /// The reviewer's finding was still open after a fix round in which the implementer changed nothing or said it could
    /// not fix it (ADR 0052). Another agent round would repeat it, so a person decides; the re-check never puts it back.
    /// </summary>
    FindingStands,

    /// <summary>
    /// The tests that failed after the base branch was merged into a continued branch are in files the task did not touch,
    /// and they fail the same way on a clean base worktree (ADR 0086). A retry cannot fix the base, so a person does.
    /// </summary>
    BaseRed,

    /// <summary>
    /// Windows stopped a child process of the task (<see cref="HostFailures"/>, ADR 0070). Not the task's fault: the re-check
    /// puts it back after each such park.
    /// </summary>
    HostFailure,

    /// <summary>
    /// The gate passed everything except changed assertions of existing tests (ADR 0203). The reason lists each change; a person
    /// approves them in the Inbox (the task goes back to the gate) or sends the task back. The re-check never puts it back.
    /// </summary>
    AssertionChanges,

    /// <summary>
    /// The pool rejected the task and left it for a person: the reason is the head of its REJECTED.md. Without a
    /// park row nothing showed it in the Inbox or in <c>pool parked</c>. The re-check never puts it back.
    /// </summary>
    Rejected,

    /// <summary>
    /// A fix round for the reviewer's finding changed nothing twice, and the implementer said why it cannot do it (ADR 0239,
    /// for example no web access, or a file outside its writable paths). A question for a person; the reason names the finding.
    /// The re-check never puts it back.
    /// </summary>
    CannotFix,

    /// <summary>
    /// The gate passed and the change is published, but it touches a path that always needs a person (ADR 0252, ADR 0258),
    /// belongs to a security task a person answered (ADR 0307) or has only tests that did not run (ADR 0336). Its
    /// pull request waits for a person's review; it is not merged into the integration branch and no retry is used. The
    /// reason carries the link. The re-check never puts it back.
    /// </summary>
    NeedsPersonReview,

    /// <summary>
    /// The gate passed, but the pull request text holds a secret and the publisher refused it before the push (ADR 0325). No retry
    /// is used and the re-check never puts it back: a person takes the secret out, or puts the task back for a new attempt.
    /// </summary>
    PublishRefused,
}

/// <summary>
/// What the code means: what the re-check does with it (<paramref name="Recheck"/>, null when it never puts the task back
/// on its own), where the page shows it, and whether it needs a person. <paramref name="EveryPark"/>: an infrastructure
/// park the re-check puts back after each park (within the daily cap), not once in the task's life, and without fresh retries.
/// </summary>
public sealed record ParkCodeProperties(PoolParkedRecheck.Cause? Recheck, PoolWaitGroup Group, string WaitCode, bool NeedsPerson, bool EveryPark = false)
{
    /// <summary>Whether the re-check may put the task back on its own.</summary>
    public bool RecheckPutsBack => Recheck is not null;
}

/// <summary>The one table of properties per park code.</summary>
public static class ParkCodes
{
    private static readonly IReadOnlyDictionary<ParkCode, ParkCodeProperties> Table = new Dictionary<ParkCode, ParkCodeProperties>
    {
        [ParkCode.ResearchFailed] = new(null, PoolWaitGroup.You, PoolWaitCodes.ResearchFailed, true),
        [ParkCode.DependencyParked] = new(PoolParkedRecheck.Cause.NotReady, PoolWaitGroup.OtherTask, PoolWaitCodes.DependencyFailed, false),
        [ParkCode.DependencyCycle] = new(PoolParkedRecheck.Cause.NotReady, PoolWaitGroup.You, PoolWaitCodes.DependencyCycle, true),
        [ParkCode.SetupRefused] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.NotReady] = new(PoolParkedRecheck.Cause.NotReady, PoolWaitGroup.You, PoolWaitCodes.Question, true),
        [ParkCode.Waiting] = new(PoolParkedRecheck.Cause.NotReady, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.NotMadeReady] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.StaleTriage] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.MasterStopped] = new(null, PoolWaitGroup.You, PoolWaitCodes.Question, true),
        // The page shows OwnerOnly instead of Parked when the park's category is one a person always decides.
        [ParkCode.AlwaysHuman] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.DecisionLimit] = new(null, PoolWaitGroup.Pool, PoolWaitCodes.DecisionLimit, false),
        [ParkCode.TriageElsewhere] = new(PoolParkedRecheck.Cause.NotReady, PoolWaitGroup.Pool, PoolWaitCodes.TriageElsewhere, false),
        [ParkCode.AlreadyDone] = new(PoolParkedRecheck.Cause.AlreadyDone, PoolWaitGroup.You, PoolWaitCodes.AlreadyDone, true),
        [ParkCode.AlreadyDoneLegacy] = new(PoolParkedRecheck.Cause.AlreadyDone, PoolWaitGroup.You, PoolWaitCodes.Question, true),
        [ParkCode.RetriesUsedUp] = new(PoolParkedRecheck.Cause.UsedUpRetries, PoolWaitGroup.You, PoolWaitCodes.RetriesUsed, true),
        [ParkCode.RetriesUsedUpStays] = new(null, PoolWaitGroup.You, PoolWaitCodes.RetriesUsed, true),
        [ParkCode.Defect] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.MergeUndone] = new(null, PoolWaitGroup.You, PoolWaitCodes.GateFinding, true),
        // A held lock or a failed helper is not the task's, and the re-check puts it back: the pool waits, not a person.
        [ParkCode.TransientLock] = new(PoolParkedRecheck.Cause.Infrastructure, PoolWaitGroup.Pool, PoolWaitCodes.Parked, false, EveryPark: true),
        [ParkCode.Interrupted] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.BlockedFiles] = new(PoolParkedRecheck.Cause.UsedUpRetries, PoolWaitGroup.You, PoolWaitCodes.BlockedFiles, true),
        [ParkCode.BlockedFilesStays] = new(null, PoolWaitGroup.You, PoolWaitCodes.BlockedFiles, true),
        [ParkCode.StaysForYou] = new(PoolParkedRecheck.Cause.UsedUpRetries, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.AnswerUndone] = new(null, PoolWaitGroup.You, PoolWaitCodes.AnswerUndone, true),
        [ParkCode.NotReadyStays] = new(null, PoolWaitGroup.You, PoolWaitCodes.Question, true),
        [ParkCode.MergeUndoneInfrastructure] = new(PoolParkedRecheck.Cause.Infrastructure, PoolWaitGroup.You, PoolWaitCodes.GateFinding, true),
        [ParkCode.MergeUndoneNotReady] = new(PoolParkedRecheck.Cause.NotReady, PoolWaitGroup.You, PoolWaitCodes.GateFinding, true),
        [ParkCode.HelperFailed] = new(PoolParkedRecheck.Cause.Infrastructure, PoolWaitGroup.Pool, PoolWaitCodes.Parked, false, EveryPark: true),
        // ADR 0054: parked by the master after a task signal. A person decides; the re-check leaves it.
        [ParkCode.SignalParked] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        // The final outcome of a used-up budget. None of them is put back by the re-check as it is.
        [ParkCode.Budget] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.BudgetPending] = new(null, PoolWaitGroup.Pool, PoolWaitCodes.Parked, false),
        [ParkCode.BudgetSplit] = new(null, PoolWaitGroup.OtherTask, PoolWaitCodes.DependsOn, false),
        // ADR 0051: like a held lock, the pool waits and the re-check puts it back; nothing of the task's budget is used.
        [ParkCode.MergeWaiting] = new(PoolParkedRecheck.Cause.Infrastructure, PoolWaitGroup.Pool, PoolWaitCodes.Parked, false, EveryPark: true),
        // ADR 0052: the agents cannot close this finding, so no re-check and no retry: a person decides.
        [ParkCode.FindingStands] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.CannotFix] = new(null, PoolWaitGroup.You, PoolWaitCodes.Question, true),
        // ADR 0086: the base branch itself is red; no retry of the task changes that.
        [ParkCode.BaseRed] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        // ADR 0203: only a person's approval of the listed assertion changes lets the gate pass them.
        [ParkCode.AssertionChanges] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        // A rejected task is left for a person; its REJECTED.md is the reason.
        [ParkCode.Rejected] = new(null, PoolWaitGroup.You, PoolWaitCodes.GateFinding, true),
        // ADR 0258: published as a draft; a person reviews and merges it.
        [ParkCode.NeedsPersonReview] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        // ADR 0325: the text of the pull request holds a secret; a person decides.
        [ParkCode.PublishRefused] = new(null, PoolWaitGroup.You, PoolWaitCodes.Parked, true),
        [ParkCode.HostFailure] = new(PoolParkedRecheck.Cause.Infrastructure, PoolWaitGroup.Pool, PoolWaitCodes.Parked, false, EveryPark: true),
    };

    public static ParkCodeProperties Of(ParkCode code) => Table[code];

    /// <summary>The stored name of a code.</summary>
    public static string Name(ParkCode code) => code.ToString();

    /// <summary>The code of a stored name; null for none or an unknown one.</summary>
    public static ParkCode? Parse(string? name) =>
        name is not null && Enum.TryParse<ParkCode>(name, out var code) && Enum.IsDefined(code) ? code : null;

    // ---------- rows without a code ----------
    // Migration 025 sets the code of the rows that exist today from these same words, in this same order. A row that
    // still has none (a direct caller of the store, never a park site) is read once through CodeOf. Nothing else
    // reads the reason text to decide what a park is.

    private static readonly string[] StayWords =
    [
        "did not decide",
        "irreversible",
        "always left to a person",
        "a person decides",
        "gave no answer",
        "defect in Autopilot",
        "decisions in this run",
        ParkTexts.MasterStoppedMarker,
    ];

    private const string UsedUpWords = "retries are used up";

    private static readonly string[] InfrastructureWords =
    [
        "creating worktree",
        "worktree add",
        "could not create the worktree",
        "could not set up the worktree",
        "worktree setup failed",
        "could not create work tree",
        "worktree is locked",
        "is already checked out",
        "in use by another process",
        "index.lock",
        ".lock': file exists",
        "git lock",
        "usage limit",
    ];

    private static readonly string[] NotReadyWords =
    [
        "not ready",
        "could not be triaged",
        "needs-human",
        "waiting",
        "waits for",
        "wait for",
        "depends on",
        "dependency",
    ];

    /// <summary>The code of a parked task: the stored one, else the one read from the reason of a row without a code.</summary>
    public static ParkCode? CodeOf(ParkedTask parked) => Parse(parked.Code) ?? Infer(parked.Reason);

    /// <summary>Whether an error text is an infrastructure error (a worktree setup, a held lock, a usage limit). Used when a park is written.</summary>
    public static bool IsInfrastructureText(string text) =>
        InfrastructureErrors.Classify(text) is not null || InfrastructureWords.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The code of a park written without one, from its reason. Null when nothing is recognised, which stays for a person.
    /// </summary>
    public static ParkCode? Infer(string reason)
    {
        reason ??= string.Empty;
        // First, as in migration 027: whatever else the text says, the host stopped the process.
        if (HostFailures.IsText(reason))
        {
            return ParkCode.HostFailure;
        }

        if (reason.StartsWith(ParkTexts.BlockedPrefix, StringComparison.Ordinal))
        {
            return HasStayWord(reason) ? ParkCode.BlockedFilesStays : ParkCode.BlockedFiles;
        }

        if (reason.StartsWith(ParkTexts.StaysPrefix, StringComparison.Ordinal))
        {
            return ParkCode.StaysForYou;
        }

        var text = ParkTexts.Original(reason);
        bool Has(string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (text.StartsWith(ParkTexts.AlreadyDonePrefix, StringComparison.Ordinal))
        {
            return ParkCode.AlreadyDone;
        }

        if (Has("Triage says needs-human: Already done"))
        {
            return ParkCode.AlreadyDoneLegacy;
        }

        if (DependencyOf(text) is not null)
        {
            return ParkCode.DependencyParked;
        }

        if (text.StartsWith("The master already made", StringComparison.Ordinal))
        {
            return ParkCode.DecisionLimit;
        }

        if (text.StartsWith("Waiting: the triage of this task is running", StringComparison.Ordinal))
        {
            return ParkCode.TriageElsewhere;
        }

        if (text.StartsWith(ParkTexts.MasterStoppedPrefix, StringComparison.Ordinal) && Has(ParkTexts.MasterStoppedMarker))
        {
            return ParkCode.MasterStopped;
        }

        if (StayWords.Any(Has))
        {
            // It stays for a person; the code keeps the page group today's words gave it.
            return Has(UsedUpWords) ? ParkCode.RetriesUsedUpStays
                : Has("merge was undone") || Has("gate rejected") ? ParkCode.MergeUndone
                : Has("answer given in Autopilot mode was undone") ? ParkCode.AnswerUndone
                : Has("needs-human") || Has("not ready") || Has("could not be triaged") ? ParkCode.NotReadyStays
                : ParkCode.AlwaysHuman;
        }

        if (Has(UsedUpWords))
        {
            return ParkCode.RetriesUsedUp;
        }

        if (Has("merge was undone") || Has("gate rejected"))
        {
            // Today's re-check also read the infrastructure and not-ready words of a merge-undone text, so that kind is kept.
            return IsInfrastructureText(text) ? ParkCode.MergeUndoneInfrastructure
                : NotReadyWords.Any(Has) ? ParkCode.MergeUndoneNotReady
                : ParkCode.MergeUndone;
        }

        if (IsInfrastructureText(text))
        {
            return ParkCode.TransientLock;
        }

        if (Has("dependency cycle"))
        {
            return ParkCode.DependencyCycle;
        }

        if (Has("answer given in Autopilot mode was undone"))
        {
            return ParkCode.AnswerUndone;
        }

        // The words of a question are not ready; the other not-ready words only say that the task waits.
        return Has("needs-human") || Has("not ready") || Has("could not be triaged") ? ParkCode.NotReady
            : NotReadyWords.Any(Has) ? ParkCode.Waiting
            : null;
    }

    /// <summary>
    /// The code for a park site whose reason carries an error message that decides what kind of park it is (a failed
    /// setup, an interrupted task): what today's words say, else <paramref name="fallback"/>.
    /// </summary>
    public static ParkCode ForText(string reason, ParkCode fallback) => Infer(reason) ?? fallback;

    /// <summary>
    /// The code of a used-up park: <see cref="ParkCode.BlockedFiles"/> when the reason names files the agents cannot
    /// write, else <see cref="ParkCode.RetriesUsedUp"/>; the "Stays" variant of either when the failure text carries a stay word.
    /// </summary>
    public static ParkCode ForUsedUpText(string reason)
    {
        reason ??= string.Empty;
        var stays = HasStayWord(reason);
        return reason.StartsWith(ParkTexts.BlockedPrefix, StringComparison.Ordinal)
            ? stays ? ParkCode.BlockedFilesStays : ParkCode.BlockedFiles
            : stays ? ParkCode.RetriesUsedUpStays : ParkCode.RetriesUsedUp;
    }

    // Whether the original reason (without what the pool or the re-check wrote ahead of it) carries a stay word.
    private static bool HasStayWord(string reason)
    {
        var text = ParkTexts.Original(reason);
        return StayWords.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The code for a not-ready park whose reason carries free text (a triage detail, an error message). Today's words
    /// still win: a stay word keeps the task for a person (shown as a question), used-up retries and infrastructure words
    /// keep their kind, and everything else is <see cref="ParkCode.NotReady"/>.
    /// </summary>
    public static ParkCode ForNotReadyText(string reason) => Infer(reason) switch
    {
        null or ParkCode.NotReady => ParkCode.NotReady,
        ParkCode.AlwaysHuman => ParkCode.NotReadyStays,
        { } other => other,
    };

    private static readonly System.Text.RegularExpressions.Regex DependencyFailedText =
        new(@"depends on a task that did not finish \(task (\S+) ", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The task a "did not finish" park waits for, or null.</summary>
    public static string? DependencyOf(string reason) =>
        DependencyFailedText.Match(reason ?? string.Empty) is { Success: true } m ? m.Groups[1].Value : null;
}
