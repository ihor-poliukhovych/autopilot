using Autopilot.Core.Runs;

namespace Autopilot.Core.Pool;

// ADR 0202: the pool writes one run of the task model (Runs/RunStateMachine, PipelineRunStore) for each attempt at a task,
// next to its own state. Nothing reads it yet. A failing write never stops the task, like ReportStage.
public sealed partial class PoolRunner
{
    // The run of the attempt each task is in now, by task id. Set once the task lock is held; removed when the attempt ends.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _taskRuns = new(StringComparer.Ordinal);

    /// <summary>Maps a stage of the slot (<see cref="PoolStages"/>) to the run state it belongs to; null for a stage that is no step.</summary>
    internal static RunState? StateOfStage(string stage) => stage switch
    {
        PoolStages.Triage => RunState.Triaging,
        PoolStages.Build or PoolStages.Spec => RunState.Building,
        PoolStages.Approve => RunState.Approving,
        PoolStages.Research or PoolStages.ResearchProposals or PoolStages.Investigate => RunState.Researching,
        PoolStages.MergeWait => RunState.WaitingToMerge,
        PoolStages.Merging => RunState.Merging,
        _ when stage.StartsWith("review round", StringComparison.Ordinal) => RunState.Approving,
        _ when stage.StartsWith(PoolStages.Build, StringComparison.Ordinal) => RunState.Building,
        _ => null,
    };

    /// <summary>Maps the end of an attempt (a <see cref="Processed"/> bucket) to the state the run ends in.</summary>
    internal static RunState EndStateOfBucket(string bucket) => bucket switch
    {
        BucketDone or BucketReport => RunState.Done,
        BucketNeedsHuman => RunState.NeedsHuman,
        BucketRejected => RunState.Failed,
        BucketStopped => RunState.Stopped,
        _ => RunState.Parked,
    };

    // Called with the task lock held. A run of the task that did not end (a pool that died in the middle of a step leaves
    // one) is continued: the loop of steps starts from its stored state. Otherwise the run of this attempt starts in Created.
    // Returns the state the loop starts from, or null when no run is kept.
    private RunState? BeginTaskRun(string id)
    {
        if (_options.TaskRuns is not { } store)
        {
            return null;
        }

        try
        {
            var at = _options.Clock.GetUtcNow();
            if (store.Current(id) is { } open && !RunStateMachine.EndsAttempt(open.State))
            {
                _taskRuns[id] = open.Id;
                store.Annotate(open.Id, at, $"Continued after a restart in state {open.State}.");
                return open.State;
            }

            _taskRuns[id] = store.CreateForAttempt(id, CurrentRunId, at).Id;
            return RunState.Created;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _taskRuns.TryRemove(id, out _);
            return null;
        }
    }

    // Called from ReportStage: the run moves to the state of the stage. The same state again is no move. A build that comes
    // before the triage stage passes through Triaging and Triaged. An illegal move is a note, not an error.
    private void MoveTaskRun(string id, string stage)
    {
        if (_options.TaskRuns is not { } store || !_taskRuns.TryGetValue(id, out var runId) || StateOfStage(stage) is not { } target)
        {
            return;
        }

        try
        {
            var at = _options.Clock.GetUtcNow();
            var current = store.Get(runId)?.State;
            if (current is null || current == target)
            {
                return;
            }

            // Build comes after triage: a run that has not been through the triage stage passes through its states.
            if (target == RunState.Building && current is RunState.Created or RunState.Triaging)
            {
                if (current == RunState.Created)
                {
                    store.Transition(runId, RunState.Triaging, at);
                }

                store.Transition(runId, RunState.Triaged, at);
                current = RunState.Triaged;
            }

            if (RunStateMachine.CanMove(current.Value, target))
            {
                store.Transition(runId, target, at, stage);
            }
            else
            {
                store.Annotate(runId, at, $"Refused move {current} to {target} at stage '{stage}'.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    // One exit: every way the attempt can end passes here, with the state it ends in and a short reason.
    private void EndTaskRun(string id, RunState end, string? reason)
    {
        if (_options.TaskRuns is not { } store || !_taskRuns.TryRemove(id, out var runId))
        {
            return;
        }

        try
        {
            var at = _options.Clock.GetUtcNow();
            var current = store.Get(runId)?.State;
            if (current is null || RunStateMachine.IsTerminal(current.Value))
            {
                return;
            }

            if (RunStateMachine.CanMove(current.Value, end))
            {
                store.Transition(runId, end, at, null, Shorten(reason));
            }
            else
            {
                store.Annotate(runId, at, $"Refused end {current} to {end}: {Shorten(reason)}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private static string? Shorten(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length <= 300 ? text.Trim() : text[..300].Trim();

    // The attempt at a task: the run is made once the task lock is held (inside the core) and ended here, whatever way the
    // attempt leaves. A cancel (pause now, Ctrl+C) ends it as Stopped; any other error, as Parked.
    private async Task<Processed> WorkOnceAsync(string id, bool unattended, Func<string?, string, string?> reserve, List<PoolDecision> decisions, List<string> bugs, List<string> cleanedUp, PoolDecisionLimit decisionLimit, Action<PoolRunEvent, string?, string?> record, Func<string, Task> aheadWait, CancellationToken ct)
    {
        try
        {
            var processed = await WorkOnceCoreAsync(id, unattended, reserve, decisions, bugs, cleanedUp, decisionLimit, record, aheadWait, ct).ConfigureAwait(false);
            EndTaskRun(id, EndStateOfBucket(processed.Bucket), processed.Message ?? processed.StopBecause ?? processed.Bucket);
            return processed;
        }
        catch (OperationCanceledException)
        {
            EndTaskRun(id, RunState.Stopped, "Stopped: the pool run was cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            EndTaskRun(id, RunState.Parked, $"Interrupted: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }
}
