using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>The closed list of what the pool master may do about a task signal (ADR 0054). The strongest is to park.</summary>
public static class SignalOutcomes
{
    /// <summary>Stop the task's run and leave the task to a person, with the reason.</summary>
    public const string Park = "park";

    /// <summary>Let the task go on and give its next attempt a note.</summary>
    public const string Attempt = "attempt";

    /// <summary>Leave the task as it is.</summary>
    public const string Leave = "leave";

    public static IReadOnlyList<string> All { get; } = [Park, Attempt, Leave];
}

/// <summary>What the master is told about a task signal: the task, the kind and the facts code collected.</summary>
public sealed record SignalQuestion(string WorkItemId, string Title, string TaskText, string Kind, IReadOnlyList<string> Facts, IReadOnlyList<string> Evidence);

/// <summary>
/// The master's answer to a task signal: one of <see cref="SignalOutcomes"/>, why, and for an attempt the note.
/// <paramref name="Failure"/> is the error of a master run that did not answer.
/// </summary>
public sealed record SignalAnswer(string Outcome, string Reason, string? Note = null, string? Failure = null);

/// <summary>Code that checks the master's answer to a task signal. An answer that does not hold leaves the task to a person.</summary>
public static class SignalGuard
{
    public const int MinReason = 20;
    public const int MinNote = 20;
    public const int MaxNote = 2000;

    /// <summary>The checked outcome, the line that says why, and the note of an attempt.</summary>
    public sealed record Outcome(string Kind, string Line, string? Note = null);

    /// <summary>
    /// Why the master may not decide about this task at all, or null when it may: the task's topic is one a person
    /// always decides (<c>alwaysAsk</c>, <c>pool.master.stayHuman</c> and the built-in categories), its text is about
    /// security or authentication, or it writes a risk path. The same limits as for the master's answers.
    /// </summary>
    public static string? PersonReason(PoolTaskInfo? info, IReadOnlyList<string> personCategories, IReadOnlyList<string> riskPaths)
    {
        if (info is null)
        {
            return null;
        }

        if (info.Topic is { } topic && personCategories.Contains(topic, StringComparer.OrdinalIgnoreCase))
        {
            return $"The task is about {topic}, which is always left to a person.";
        }

        if (MasterGuard.IsSecurityOrAuth(info.Title + "\n" + info.Body))
        {
            return "The task is about security or authentication, which is left to a person.";
        }

        var writePaths = info.PathSource == PathSource.Project ? [] : info.Paths;
        return MasterGuard.TouchesRiskPath(writePaths, riskPaths) ? "The task writes a risk path, so a person decides." : null;
    }

    /// <summary><paramref name="attemptUsed"/>: the task already had its one more attempt after a signal.</summary>
    public static Outcome Check(SignalAnswer answer, bool attemptUsed)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var reason = ParkReviewGuard.OneLine(answer.Reason);
        if (!SignalOutcomes.All.Contains(answer.Outcome, StringComparer.Ordinal))
        {
            return new Outcome(SignalOutcomes.Park, $"The master answered \"{ParkReviewGuard.OneLine(answer.Outcome)}\", which is not on the list, so a person decides.");
        }

        if (answer.Outcome == SignalOutcomes.Park)
        {
            return new Outcome(SignalOutcomes.Park, reason.Length > 0 ? reason : "The pool master left it to a person.");
        }

        if (reason.Length < MinReason)
        {
            return new Outcome(SignalOutcomes.Park, $"The master chose {answer.Outcome} without a reason a person can check, so a person decides.");
        }

        if (answer.Outcome == SignalOutcomes.Leave)
        {
            return new Outcome(SignalOutcomes.Leave, reason);
        }

        var note = answer.Note?.Trim() ?? string.Empty;
        if (note.Length is < MinNote or > MaxNote)
        {
            return new Outcome(SignalOutcomes.Park, "The master chose one more attempt without a real note for it, so a person decides.");
        }

        if (attemptUsed)
        {
            return new Outcome(SignalOutcomes.Park, "The task already had its one more attempt after a task signal, so a person decides now. The master said: " + reason);
        }

        return new Outcome(SignalOutcomes.Attempt, reason, note);
    }
}

/// <summary>What <see cref="TaskSignalActor.DecideAsync"/> did.</summary>
/// <param name="Outcome">One of <see cref="SignalOutcomes"/> when a decision was made; null when none was.</param>
/// <param name="Decision">The stored decision; null when none was made.</param>
/// <param name="Again">True when the master could not be asked or did not answer: the signal may be tried again later.</param>
public sealed record SignalDecisionResult(string? Outcome, PoolDecision? Decision, string Message, bool Again = false);

/// <summary>
/// The actor for task signals (ADR 0054). While Autopilot mode is on, a signal with the verdict "problem" becomes one
/// decision of the pool master for the task: park it for a person, give it one more attempt with a note, or leave it.
/// The decision is a <see cref="DecisionKinds.Signal"/> decision, stored and listed like the master's other decisions,
/// and a person can undo it. The master never does more than park, and a task a person always decides is parked
/// without asking the model. While the mode is off nothing happens here.
/// </summary>
public sealed class TaskSignalActor(PoolStateStore state, PoolService pool, IPoolTasks? tasks, IPoolMaster? master, Func<PoolConfig> config, Func<IReadOnlyList<string>> riskPaths, TimeProvider clock)
{
    public const string ParkedAnswer = "Parked for a person.";
    public const string LeftAnswer = "Left as it is.";
    public const string AttemptAnswer = "One more attempt with this note: ";

    /// <summary>The start of the reason a task parked by a signal decision carries.</summary>
    public const string ParkPrefix = "Stopped after a task signal";

    /// <summary>The question of the decision: what the signal said. One decision is made per such question and task.</summary>
    public static string QuestionOf(TaskSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return $"Task signal {signal.Kind} on {signal.ShortHead}: {signal.Summary}";
    }

    /// <summary>
    /// Decides about one signal. <paramref name="mayAskMaster"/> counts the master run (false: try again later);
    /// <paramref name="asked"/> hears whether the master really answered.
    /// </summary>
    public async Task<SignalDecisionResult> DecideAsync(TaskSignal signal, Func<string, bool> mayAskMaster, Action<string, bool> asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(mayAskMaster);
        ArgumentNullException.ThrowIfNull(asked);
        var settings = config();
        var id = signal.TaskId;
        if (signal.Verdict != SelfCheckVerdicts.Problem)
        {
            return None("Only a signal with the verdict problem is acted on.");
        }

        if (!PoolSelfCheck.ModeOn(settings, state.AutopilotMode()))
        {
            return None("Autopilot mode is off: the signal is written and shown, and nothing acts on it.");
        }

        var question = QuestionOf(signal);
        var earlier = state.Decisions().Where(d => d.Kind == DecisionKinds.Signal && d.WorkItemId == id).ToList();
        if (earlier.Any(d => d.Question == question))
        {
            return None("This signal already has its decision.");
        }

        if (!SelfAnsweredAudit.IsRunning(state, id))
        {
            return None("The task no longer runs.");
        }

        PoolTaskInfo? info = null;
        if (tasks is not null)
        {
            try
            {
                info = await tasks.DescribeAsync(id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                info = null;
            }
        }

        IReadOnlyList<string> person = [.. PoolCategories.All, .. settings.AlwaysAsk, .. PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode()).StayHuman?.Value ?? settings.Master.StayHuman];
        if (SignalGuard.PersonReason(info, person, riskPaths()) is { } stays)
        {
            return Apply(signal, question, new SignalGuard.Outcome(SignalOutcomes.Park, stays));
        }

        if (master is null || !settings.Master.Enabled)
        {
            return None("There is no pool master to decide.");
        }

        if (!mayAskMaster(id))
        {
            return new SignalDecisionResult(null, null, "The master has no room for a decision now.", Again: true);
        }

        SignalAnswer answer;
        try
        {
            answer = await master.DecideSignalAsync(new SignalQuestion(id, info?.Title ?? "Task " + id, info?.Body ?? string.Empty, signal.Kind, signal.Facts, signal.Evidence), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            answer = new SignalAnswer(SignalOutcomes.Leave, string.Empty, Failure: ex.Message);
        }

        asked(id, answer.Failure is null);
        if (answer.Failure is not null)
        {
            return new SignalDecisionResult(null, null, "The master gave no answer: " + ParkReviewGuard.OneLine(answer.Failure), Again: true);
        }

        var attemptUsed = earlier.Any(d => d.RevertedAt is null && d.Answer.StartsWith(AttemptAnswer, StringComparison.Ordinal));
        return Apply(signal, question, SignalGuard.Check(answer, attemptUsed));
    }

    private static SignalDecisionResult None(string message) => new(null, null, message);

    private SignalDecisionResult Apply(TaskSignal signal, string question, SignalGuard.Outcome outcome)
    {
        var now = clock.GetUtcNow();
        var id = signal.TaskId;
        string answer;
        switch (outcome.Kind)
        {
            case SignalOutcomes.Park:
                answer = ParkedAnswer;
                pool.Remove(id);
                state.Park(id, null, $"{ParkPrefix} ({signal.Kind}): {outcome.Line} What the self-check saw: {signal.Summary}.", now, ParkCode.SignalParked);
                break;
            case SignalOutcomes.Attempt:
                answer = AttemptAnswer + outcome.Note;
                state.AddNote(id, outcome.Note!, now);
                break;
            default:
                answer = LeftAnswer;
                break;
        }

        var decision = state.AddDecision(id, DecisionKinds.Signal, question, answer, outcome.Line, null, now);
        return new SignalDecisionResult(outcome.Kind, decision, $"{answer} {outcome.Line}");
    }

    /// <summary>
    /// Undoes a signal decision: a parked task goes back in the pool, the note of an attempt is taken away, and a
    /// "left as it is" is only marked undone. A task that runs now is not put back a second time.
    /// </summary>
    public static bool Undo(PoolStateStore state, PoolService pool, PoolDecision decision, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(decision);
        var id = decision.WorkItemId;
        if (decision.Answer == ParkedAnswer)
        {
            // Only the park this decision made is lifted: a later park of the task for another reason stays.
            if (state.Parked().FirstOrDefault(p => p.WorkItemId == id) is { } parked && parked.Reason.StartsWith(ParkPrefix, StringComparison.Ordinal))
            {
                state.Unpark(id);
                pool.Add(id);
            }
        }
        else if (decision.Answer.StartsWith(AttemptAnswer, StringComparison.Ordinal))
        {
            state.RemoveNote(id, decision.Answer[AttemptAnswer.Length..]);
        }

        return state.Revert(decision.Id, at);
    }
}
