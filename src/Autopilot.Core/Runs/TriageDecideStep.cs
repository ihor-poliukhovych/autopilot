namespace Autopilot.Core.Runs;

/// <summary>The outcome of Triage Decide.</summary>
public enum TriageOutcome
{
    Qualified,
    NeedsHuman,
}

/// <summary>A decision with the reason a person can read.</summary>
public sealed record TriageDecision(TriageOutcome Outcome, string Reason);

/// <summary>The result of the Decide step. <see cref="Decision"/> is null when the step could not decide; <see cref="Error"/> says why.</summary>
public sealed record TriageDecideResult(PipelineRun Run, TriageDecision? Decision, string? Error)
{
    public bool Succeeded => Decision is not null;
}

/// <summary>
/// Triage step 2, Decide (task 576, slice 4). Turns the task recorded by Read Task into qualified or needs-human
/// with a reason, and moves the run state. Plain rules, no model: the same task always gives the same decision.
/// </summary>
public sealed class TriageDecideStep(PipelineRunStore store)
{
    private const string Prefix = "decide: ";
    private const int MinDescriptionLength = 20;
    private static readonly string[] HoldTags = ["needs-human", "blocked", "on-hold"];

    /// <summary>Pure rules over the read task.</summary>
    public static TriageDecision Decide(TriageTaskSnapshot task)
    {
        var hold = task.Tags.FirstOrDefault(t => HoldTags.Contains(t, StringComparer.OrdinalIgnoreCase));
        if (hold is not null)
        {
            return new TriageDecision(TriageOutcome.NeedsHuman, $"The task has the tag '{hold}'.");
        }

        var description = task.Description?.Trim() ?? string.Empty;
        if (description.Length == 0)
        {
            return new TriageDecision(TriageOutcome.NeedsHuman, "The task has no description.");
        }

        if (description.Length < MinDescriptionLength)
        {
            return new TriageDecision(TriageOutcome.NeedsHuman, $"The description is too short to act on ({description.Length} characters, at least {MinDescriptionLength}).");
        }

        return new TriageDecision(TriageOutcome.Qualified, "The task has a title and a description that can be acted on.");
    }

    public TriageDecideResult Run(string runId, DateTimeOffset at)
    {
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");

        if (run.State is RunState.Triaged or RunState.NeedsHuman)
        {
            // Deciding again must not log a second decision: return what was recorded.
            var recorded = RecordedDecision(runId);
            return recorded is null
                ? new TriageDecideResult(run, null, $"Run {runId} is {run.State} but has no recorded decision.")
                : new TriageDecideResult(run, recorded, null);
        }

        if (run.State != RunState.Triaging)
        {
            throw new IllegalTransitionException(run.State, RunState.Triaged);
        }

        var task = TriageReadStep.RecordedSnapshot(store, runId);
        if (task is null)
        {
            var error = $"Run {runId} has no read task to decide on.";
            return new TriageDecideResult(store.Transition(runId, RunState.Failed, at, Prefix + error), null, error);
        }

        var decision = Decide(task);
        var to = decision.Outcome == TriageOutcome.Qualified ? RunState.Triaged : RunState.NeedsHuman;
        var moved = store.Transition(runId, to, at, $"{Prefix}{decision.Outcome}: {decision.Reason}");
        return new TriageDecideResult(moved, decision, null);
    }

    /// <summary>The decision as the latest Decide step recorded it, or null when none did.</summary>
    public TriageDecision? RecordedDecision(string runId) => LatestDecisionEvent(runId) is { } e ? Parse(e.Note!) : null;

    /// <summary>The event of the latest Decide step. Each decision, including one made after a NeedsHuman run went back to Triaging, is a separate event with its own id.</summary>
    public RunEvent? LatestDecisionEvent(string runId) =>
        store.Events(runId)
            .LastOrDefault(e => e.Note is not null && e.Note.StartsWith(Prefix, StringComparison.Ordinal) && e.ToState is RunState.Triaged or RunState.NeedsHuman);

    private static TriageDecision Parse(string note)
    {
        var body = note[Prefix.Length..];
        var split = body.IndexOf(": ", StringComparison.Ordinal);
        return new TriageDecision(Enum.Parse<TriageOutcome>(body[..split]), body[(split + 2)..]);
    }
}
