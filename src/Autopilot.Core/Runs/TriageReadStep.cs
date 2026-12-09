using System.Text.Json;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Runs;

/// <summary>What Triage read from the tracker: the task's title, description, comments and tags.</summary>
public sealed record TriageTaskSnapshot(string Title, string Description, IReadOnlyList<TrackerComment> Comments, IReadOnlyList<string> Tags);

/// <summary>The result of the Read Task step. <see cref="Task"/> is null when the step failed; <see cref="Error"/> says why.</summary>
public sealed record TriageReadResult(PipelineRun Run, TriageTaskSnapshot? Task, string? Error)
{
    public bool Succeeded => Task is not null;
}

/// <summary>
/// Triage step 1, Read Task (task 576, slice 3). Reads the run's task through the existing
/// <see cref="IWorkItemTracker"/> and records it on the run's event log (the note of the move to Triaging).
/// A task the tracker does not return moves the run to Failed with a clear note.
/// </summary>
public sealed class TriageReadStep(IWorkItemTracker tracker, PipelineRunStore store)
{
    private const string Prefix = "read-task: ";

    public async Task<TriageReadResult> RunAsync(string runId, DateTimeOffset at, CancellationToken ct)
    {
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        if (run.State == RunState.Triaging)
        {
            // Running the step again must not log a second read: return what was recorded.
            var recorded = RecordedSnapshot(store, runId);
            return recorded is null
                ? new TriageReadResult(run, null, $"Run {runId} is qualifying but has no recorded task.")
                : new TriageReadResult(run, recorded, null);
        }

        // Created and NeedsHuman may move to Triaging; any other state throws IllegalTransitionException.
        if (!RunStateMachine.CanMove(run.State, RunState.Triaging))
        {
            throw new IllegalTransitionException(run.State, RunState.Triaging);
        }

        var items = await tracker.ReadAsync(ct);
        var item = items.FirstOrDefault(i => i.ExternalId == run.TaskId);
        if (item is null)
        {
            var error = $"Task {run.TaskId} was not found in {tracker.Name}.";
            return new TriageReadResult(store.Transition(runId, RunState.Failed, at, Prefix + error), null, error);
        }

        var snapshot = new TriageTaskSnapshot(item.Title, item.Body, item.Comments ?? [], item.Labels);
        var moved = store.Transition(runId, RunState.Triaging, at, Prefix + JsonSerializer.Serialize(snapshot));
        return new TriageReadResult(moved, snapshot, null);
    }

    /// <summary>The task as the latest Read Task step recorded it, or null when none did.</summary>
    public static TriageTaskSnapshot? RecordedSnapshot(PipelineRunStore store, string runId)
    {
        var note = store.Events(runId)
            .LastOrDefault(e => e.ToState == RunState.Triaging && e.Note is not null && e.Note.StartsWith(Prefix, StringComparison.Ordinal))
            ?.Note;
        return note is null ? null : JsonSerializer.Deserialize<TriageTaskSnapshot>(note[Prefix.Length..]);
    }
}
