using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>Who ends a parked card. The pool master may use every ending except <see cref="ParkedEndings.TakeIt"/> (D-069).</summary>
public enum EndingActor
{
    Person,
    Master,
}

/// <summary>
/// The ways a parked task ends (D-069): retry with a note, close as done, close as not needed, take it. Each one removes
/// the parked entry, so the card leaves the Inbox. The master uses the same calls with its reason; every use is a decision.
/// </summary>
public static class ParkedEndings
{
    public const string RetryKind = "parked-retry";
    public const string CloseDoneKind = "parked-close-done";
    public const string CloseNotNeededKind = "parked-close-not-needed";

    /// <summary>The question of the decision the master stores when it ends a parked card (not an answer to triage).</summary>
    public const string EndingQuestion = "Parked task";

    private const string ReviewerHeading = "The reviewer asked for:";
    private const int LeftoverMax = 200;

    /// <summary>The comment a retry note is stored as; the agent reads it as a person's binding point (ADR 0268).</summary>
    public static string RetryComment(string note) => "Note for the retry:\n\n" + note.Trim();

    /// <summary>The sentence "pool unpark" and the Inbox show: what a send-back does with the task's comments.</summary>
    public const string CommentsGivenToAgent = "The comments written on the task since its last implementer run will be given to the agent and the reviewer.";

    /// <summary>The comment, fresh retries, and the task is back in the pool.</summary>
    public static void RetryWithNote(LocalTaskService tasks, PoolStateStore state, PoolService pool, int number, string note, string author, EndingActor actor = EndingActor.Person, string? reason = null, string? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            throw new ArgumentException("Write the note first.");
        }

        // The id the pool knows the task by: the tracker id for a tracker copy, else the number.
        var id = taskId ?? Id(number);
        Exists(tasks, number);
        tasks.Comment(number, RetryComment(note), author);
        state.Unpark(id); // also gives the task its retries again
        pool.Add(id);
        Decide(state, actor, id, RetryKind, "Retry with a note: " + note.Trim(), reason);
    }

    /// <summary>
    /// Approves the assertion changes the gate held the task for (ADR 0203): they are recorded for the task and the gated head
    /// commit, a comment says so, and the task is back in the pool, where the gate passes those changes. Fresh retries are not given.
    /// </summary>
    public static void ApproveAssertionChanges(LocalTaskService tasks, PoolStateStore state, PoolService pool, Gate.AssertionApprovalStore approvals, int number, string author, DateTimeOffset now) =>
        ApproveAssertionChanges(tasks, state, pool, approvals, number, Id(number), author, now);

    /// <summary>
    /// Same, for the id the pool and the approval store know the task by: on a tracker project that is the tracker id the run was
    /// made with (#891), not the task number.
    /// </summary>
    public static void ApproveAssertionChanges(LocalTaskService tasks, PoolStateStore state, PoolService pool, Gate.AssertionApprovalStore approvals, int number, string id, string author, DateTimeOffset now)
    {
        Exists(tasks, number);
        var held = approvals.Pending(id) ?? throw new InvalidOperationException($"Task {number} has no assertion changes waiting for approval.");
        approvals.Approve(id, now);
        tasks.Comment(number, "Approved the assertion changes the gate held (head " + held.Head[..Math.Min(12, held.Head.Length)] + "):\n\n"
            + string.Join("\n", held.Changes.Select(c => $"- {c.File}: `{c.Old}`" + (c.New.Length == 0 ? " (removed)" : $" -> `{c.New}`") + c.Place)), author);
        state.Unpark(id);
        pool.Add(id);
    }

    /// <summary>Closes the task, takes it out of the pool and drops its parked entry.</summary>
    public static void Close(LocalTaskService tasks, PoolStateStore state, PoolService pool, int number, bool done, string author, EndingActor actor = EndingActor.Person, string? reason = null)
    {
        var id = Id(number);
        Exists(tasks, number);
        tasks.Comment(number, done ? "Closed as done from the Inbox." : "Closed from the Inbox: not needed.", author);
        tasks.Close(number, author);
        pool.Remove(id);
        state.Unpark(id);
        Decide(state, actor, id, done ? CloseDoneKind : CloseNotNeededKind, done ? "Close as done" : "Close (not needed)", reason);
    }

    /// <summary>A person does the task: it leaves the pool and gets the label <c>person</c>. The master never calls this.</summary>
    public static void TakeIt(LocalTaskService tasks, PoolStateStore state, PoolService pool, int number, string author, EndingActor actor = EndingActor.Person)
    {
        if (actor == EndingActor.Master)
        {
            throw new InvalidOperationException("Take it myself stays with the person; the master never uses it.");
        }

        var id = Id(number);
        Exists(tasks, number);
        tasks.ChangeLabels(number, [OptionAction.PersonLabel], null);
        pool.Remove(id);
        state.Unpark(id);
    }

    /// <summary>What is left, in one line: the reviewer's first request for a gate rejection, else the first line of the reason.</summary>
    public static string Leftover(string? parkReason)
    {
        if (string.IsNullOrWhiteSpace(parkReason))
        {
            return string.Empty;
        }

        var lines = parkReason.Split('\n').Select(l => l.Trim()).ToList();
        var at = lines.FindIndex(l => l.StartsWith(ReviewerHeading, StringComparison.Ordinal));
        var line = at >= 0 && lines.Skip(at + 1).FirstOrDefault(l => l.Length > 0) is { } request
            ? request.TrimStart('-', ' ')
            : lines.FirstOrDefault(l => l.Length > 0) ?? string.Empty;
        return line.Length <= LeftoverMax ? line : line[..(LeftoverMax - 1)] + "…";
    }

    private static void Decide(PoolStateStore state, EndingActor actor, string id, string kind, string answer, string? reason)
    {
        if (actor == EndingActor.Master)
        {
            state.AddDecision(id, "answer", EndingQuestion, answer, string.IsNullOrWhiteSpace(reason) ? "No reason given." : reason, null, TimeProvider.System.GetUtcNow());
        }
    }

    private static void Exists(LocalTaskService tasks, int number)
    {
        if (tasks.Get(number) is null)
        {
            throw new ArgumentException($"There is no task {number}.");
        }
    }

    private static string Id(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
