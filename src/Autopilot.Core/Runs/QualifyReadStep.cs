using System.Text.Json;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Runs;

/// <summary>What Qualify read from the tracker: the task's title, description, comments and tags.</summary>
public sealed record QualifyTaskSnapshot(string Title, string Description, IReadOnlyList<TrackerComment> Comments, IReadOnlyList<string> Tags);

/// <summary>The result of the Read Task step. <see cref="Task"/> is null when the step failed; <see cref="Error"/> says why.</summary>
public sealed record QualifyReadResult(PipelineRun Run, QualifyTaskSnapshot? Task, string? Error)
{
    public bool Succeeded => Task is not null;
}

/// <summary>
/// Qualify step 1, Read Task (task 576, slice 3). Reads the run's task through the existing
/// <see cref="IWorkItemTracker"/> and records it on the run's event log (the note of the move to Qualifying).
/// A task the tracker does not return moves the run to Failed with a clear note.
/// </summary>
public sealed class QualifyReadStep(IWorkItemTracker tracker, PipelineRunStore store)
{
    private const string Prefix = "read-task: ";

    public async Task<QualifyReadResult> RunAsync(string runId, DateTimeOffset at, CancellationToken ct)
    {
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        if (run.State == RunState.Qualifying)
        {
            // Running the step again must not log a second read: return what was recorded.
            var recorded = RecordedSnapshot(store, runId);
            return recorded is null
                ? new QualifyReadResult(run, null, $"Run {runId} is qualifying but has no recorded task.")
                : new QualifyReadResult(run, recorded, null);
        }

        // Created and NeedsHuman may move to Qualifying; any other state throws IllegalTransitionException.
        if (!RunStateMachine.CanMove(run.State, RunState.Qualifying))
        {
            throw new IllegalTransitionException(run.State, RunState.Qualifying);
        }

        var items = await tracker.ReadAsync(ct);
        var item = items.FirstOrDefault(i => i.ExternalId == run.TaskId);
        if (item is null)
        {
            var error = $"Task {run.TaskId} was not found in {tracker.Name}.";
            return new QualifyReadResult(store.Transition(runId, RunState.Failed, at, Prefix + error), null, error);
        }

        var snapshot = new QualifyTaskSnapshot(item.Title, item.Body, item.Comments ?? [], item.Labels);
        var moved = store.Transition(runId, RunState.Qualifying, at, Prefix + JsonSerializer.Serialize(snapshot));
        return new QualifyReadResult(moved, snapshot, null);
    }

    /// <summary>The task as the latest Read Task step recorded it, or null when none did.</summary>
    public static QualifyTaskSnapshot? RecordedSnapshot(PipelineRunStore store, string runId)
    {
        var note = store.Events(runId)
            .LastOrDefault(e => e.ToState == RunState.Qualifying && e.Note is not null && e.Note.StartsWith(Prefix, StringComparison.Ordinal))
            ?.Note;
        return note is null ? null : JsonSerializer.Deserialize<QualifyTaskSnapshot>(note[Prefix.Length..]);
    }
}
