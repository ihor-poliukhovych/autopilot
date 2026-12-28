namespace Autopilot.Web;

/// <summary>
/// One Inbox item as the home card shows it: the text of the Inbox, a tone and one button. <see cref="Ref"/> is how a person
/// names its task ("#12"); null for an item that is about no task.
/// </summary>
public sealed record OverviewNeed(string Kind, string Id, string Title, DateTimeOffset CreatedAt, string Label, string Tone, string Button, string Href, string? Ref);

/// <summary>A task a pool slot works on right now. <see cref="Id"/> is its task number.</summary>
public sealed record OverviewSlot(string Id, string Title, string? Step, int Minutes);

/// <summary>
/// The pool numbers of a project, counted as the Pool page counts them: <see cref="Waiting"/> is queued for another task, a slot
/// or held by the pool, <see cref="OnHold"/> waits for you, <see cref="ReadyToMerge"/> is its drafts and rated pull requests that
/// wait. <see cref="UpdatedAt"/> is when they were read.
/// </summary>
public sealed record OverviewPool(int InWork, int Waiting, int OnHold, int ReadyToMerge, DateTimeOffset UpdatedAt);

/// <summary>The card of one project. <see cref="Error"/> is set when the project could not be read; the other fields are then empty.</summary>
public sealed record ProjectOverview(string Key, string Name)
{
    public string? Error { get; init; }

    /// <summary>Running, Stopped, Paused by you, All done or No tasks yet.</summary>
    public string State { get; init; } = ProjectOverviewRules.NoTasks;

    public int Closed { get; init; }

    public int Total { get; init; }

    /// <summary>Closed out of all tasks, rounded down; null when the project has no task (no bar).</summary>
    public int? Percent => ProjectOverviewRules.Percent(Closed, Total);

    public int Left => Math.Max(0, Total - Closed);

    /// <summary>How many Inbox items wait for a person (all of them, not only the three shown).</summary>
    public int NeedCount { get; init; }

    public IReadOnlyList<OverviewNeed> Needs { get; init; } = [];

    public OverviewPool Pool { get; init; } = new(0, 0, 0, 0, DateTimeOffset.UnixEpoch);

    public IReadOnlyList<OverviewSlot> Slots { get; init; } = [];

    public DateTimeOffset? LastRun { get; init; }

    /// <summary>"start" or "resume" when there is something to start; null otherwise.</summary>
    public string? Action { get; init; }

    /// <summary>Issue 1012: what the workspace stores as a schedule that is on but has no job in the system's scheduler (a line each).</summary>
    public IReadOnlyList<string> MissingSchedules { get; init; } = [];

    /// <summary>The command that installs the missing schedules again; null when none is missing.</summary>
    public string? ReinstallCommand { get; init; }

    public bool Big => State == ProjectOverviewRules.Running || NeedCount > 0;
}

/// <summary>
/// The whole home page: the cards in their order, the sum above them and the alerts of the whole workspace (a lost sign-in,
/// a failed self-update), which belong to no project and are listed once.
/// </summary>
public sealed record OverviewView(IReadOnlyList<ProjectOverview> Projects, OverviewTotals Totals, IReadOnlyList<OverviewNeed> Alerts);

/// <summary>The numbers of the line above the cards.</summary>
public sealed record OverviewTotals(int Need, int RunningPools, int InWork, int Waiting);

/// <summary>The rules of the home overview; pure, so one test can show each.</summary>
public static class ProjectOverviewRules
{
    public const string Running = "Running";
    public const string Stopped = "Stopped";
    public const string PausedByYou = "Paused by you";
    public const string AllDone = "All done";
    public const string NoTasks = "No tasks yet";
    public const int MaxNeeds = 3;

    /// <summary>Closed out of all tasks, rounded down, so 100 means that nothing is left. Null without tasks.</summary>
    public static int? Percent(int closed, int total) => total <= 0 ? null : (int)((long)Math.Clamp(closed, 0, total) * 100 / total);

    public static string StateOf(int closed, int total, bool alive, bool personPause)
    {
        if (total <= 0)
        {
            return NoTasks;
        }

        if (alive && !personPause)
        {
            return Running;
        }

        if (personPause)
        {
            return PausedByYou;
        }

        return closed >= total ? AllDone : Stopped;
    }

    /// <summary>Start or Resume only when something is waiting to start and no run works.</summary>
    public static string? ActionOf(string state, int waiting) =>
        waiting <= 0 ? null : state switch { Stopped => "start", PausedByYou => "resume", _ => null };

    /// <summary>True for an Inbox item that every project lists because it is about the whole workspace.</summary>
    public static bool IsWorkspaceAlert(string kind) => kind is InboxKinds.SignIn or InboxKinds.SelfUpdate;

    /// <summary>
    /// The tone of an Inbox item: red only for something that failed, amber for a decision that waits, grey for what is only
    /// to know (tests that passed on a rerun).
    /// </summary>
    public static string ToneOf(InboxItem item) => item.Kind switch
    {
        InboxKinds.Parked => item.ParkReason is { } r && FailedWords.IsMatch(r) ? "bad" : "warn",
        InboxKinds.BaseRed or InboxKinds.Schedule or InboxKinds.SyncFailing or InboxKinds.SelfUpdate or InboxKinds.SignIn => "bad",
        InboxKinds.Flaky => "info",
        InboxKinds.Report => "ok",
        _ => "warn",
    };

    private static readonly System.Text.RegularExpressions.Regex FailedWords = new(
        @"fail|reject|undone|undid|rolled back|revert|stopped|error|conflict|\bred\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static string LabelOf(InboxItem item, string tone) => item.Kind switch
    {
        InboxKinds.Question => "Question",
        InboxKinds.Done => "Review",
        InboxKinds.Report => "Report",
        InboxKinds.Paused => "Paused",
        InboxKinds.Flaky => "For information",
        InboxKinds.AcceptanceRemoval => "Approval",
        _ => tone == "bad" ? "Failed" : "Approval",
    };

    public static string ButtonOf(InboxItem item) => item.Kind switch
    {
        InboxKinds.Question => "Answer",
        InboxKinds.Done => "Review",
        _ => "Open",
    };

    /// <summary>Cards that need a person first, then running pools, then the rest by last activity (newest first), then by name.</summary>
    public static IReadOnlyList<ProjectOverview> Order(IEnumerable<ProjectOverview> cards) =>
        [.. cards
            .OrderBy(c => c.NeedCount > 0 ? 0 : c.State == Running ? 1 : 2)
            .ThenByDescending(c => c.LastRun ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];

    public static OverviewTotals TotalsOf(IEnumerable<ProjectOverview> cards, int alerts = 0)
    {
        var list = cards.Where(c => c.Error is null).ToList();
        var running = list.Where(c => c.State == Running).ToList();
        return new OverviewTotals(list.Sum(c => c.NeedCount) + alerts, running.Count, running.Sum(c => c.Pool.InWork), list.Sum(c => c.Pool.Waiting));
    }
}
