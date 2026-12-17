using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// The audit of answers the master gave in Autopilot mode to questions that normally wait for a person
/// (<see cref="PoolDecision.SelfAnsweredForHuman"/>), and the one-click undo of such an answer.
/// </summary>
public static class SelfAnsweredAudit
{
    /// <summary>The self-answered decisions that were not undone, newest first.</summary>
    public static IReadOnlyList<PoolDecision> List(PoolStateStore state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return [.. state.Decisions().Where(d => d.SelfAnsweredForHuman && d.RevertedAt is null)];
    }

    /// <summary>
    /// Undoes a decision like the existing master-decision revert (the master's answer blocks leave the task, the
    /// decision gets RevertedAt, the task goes back in the pool). A self-answered decision also parks the task
    /// again, so the master does not answer the reopened question a second time. False for an unknown or
    /// already undone decision; nothing changes then.
    /// </summary>
    public static bool Undo(PoolStateStore state, PoolService pool, LocalTaskService? tasks, long id, string author, DateTimeOffset at, Autopilot.Core.Local.TriageStore? triage = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        var decision = state.Decision(id);
        if (decision is null || decision.RevertedAt is not null)
        {
            return false;
        }

        if (decision.Kind == DecisionKinds.PutBack)
        {
            return UndoPutBack(state, pool, tasks, decision, author, at);
        }

        if (decision.Kind == DecisionKinds.BudgetEnd)
        {
            return TaskBudgetEnd.Undo(state, pool, tasks, decision, author, at);
        }

        if (decision.Kind == DecisionKinds.WeeklyCheck)
        {
            return WeeklyCheckReview.Undo(state, tasks, decision, author, at);
        }

        if (decision.Kind == DecisionKinds.AlreadyDone)
        {
            return AlreadyDoneClose.Undo(state, tasks, decision, author, at);
        }

        if (decision.Kind == DecisionKinds.PersonTask)
        {
            if (tasks is not null && LocalTaskService.TryParseNumber(decision.WorkItemId, out var labelled) && tasks.Get(labelled) is not null)
            {
                tasks.ChangeLabels(labelled, [PersonTasks.Label], null);
            }

            return UndoOutsidePool(state, tasks, decision, author, at, triage);
        }

        if (decision.Kind == DecisionKinds.DependsOn)
        {
            return DependencyLinks.Undo(state, tasks, decision, at);
        }

        if (decision.Kind == DecisionKinds.ProcessImprovement)
        {
            return ProcessImprovementReview.Undo(state, pool, decision, at);
        }

        if (decision.Kind == DecisionKinds.IntakeEntry)
        {
            return IntakePoolReview.Undo(state, pool, decision, at);
        }

        if (decision.Kind == DecisionKinds.Signal)
        {
            return TaskSignalActor.Undo(state, pool, decision, at);
        }

        if (decision.Kind == DecisionKinds.Answer && decision.OutsidePool)
        {
            return UndoOutsidePool(state, tasks, decision, author, at, triage);
        }

        if (decision.Kind == DecisionKinds.Answer && tasks is not null && LocalTaskService.TryParseNumber(decision.WorkItemId, out var number) && tasks.Get(number) is { } task)
        {
            tasks.Update(number, null, MasterGuard.RetractAnswers(task.Body), author);
        }

        state.Revert(id, at);
        state.Unpark(decision.WorkItemId);
        pool.Add(decision.WorkItemId);
        if (decision.SelfAnsweredForHuman)
        {
            state.Park(decision.WorkItemId, decision.Category, "The answer given in Autopilot mode was undone; a person answers this question.", at, ParkCode.AnswerUndone);
        }

        return true;
    }

    // #843: an answer the master gave to a task outside the pool leaves the task and the saved triage verdict comes back, so
    // the question shows in the Inbox again. No agent runs; the task is neither added to the pool nor parked.
    private static bool UndoOutsidePool(PoolStateStore state, LocalTaskService? tasks, PoolDecision decision, string author, DateTimeOffset at, Autopilot.Core.Local.TriageStore? triage)
    {
        if (tasks is not null && LocalTaskService.TryParseNumber(decision.WorkItemId, out var number) && tasks.Get(number) is { } task)
        {
            tasks.Update(number, null, MasterGuard.RetractAnswers(task.Body), author);
        }

        if (triage is not null && state.Review().Triage(decision.Id) is { } json)
        {
            // The verdict is for the text as it was; the text is back, so the verdict holds for it (its hash is read again).
            var record = System.Text.Json.JsonSerializer.Deserialize<Autopilot.Core.Local.TriageStore.TriageRecord>(json, Autopilot.Core.Config.ConfigLoader.JsonOptions);
            if (record is not null && tasks is not null && LocalTaskService.TryParseNumber(decision.WorkItemId, out var again) && tasks.Get(again) is { } current)
            {
                record = record with { TextHash = Autopilot.Core.Local.TriageStore.TextHash(new WorkItem(decision.WorkItemId, current.Title, current.Body, [])) };
                json = System.Text.Json.JsonSerializer.Serialize(record, Autopilot.Core.Config.ConfigLoader.JsonOptions);
            }

            Directory.CreateDirectory(triage.Folder);
            File.WriteAllText(triage.JsonPath(decision.WorkItemId), json);
        }

        state.Review().ClearNote(decision.WorkItemId);
        state.Revert(decision.Id, at);
        return true;
    }

    /// <summary>How the question of a put-back decision starts, before the park reason.</summary>
    public const string ParkedPrefix = "Parked: ";

    /// <summary>True while an agent works on the task.</summary>
    public static bool IsRunning(PoolStateStore state, string workItemId)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Slots().Any(s => s.WorkItemId == workItemId && s.State == "running");
    }

    // A put-back is undone by parking the task again as it stood: the same reason and category, the same counted
    // failures, without the note the put-back added, and held so the re-check does not take it back. A task that runs
    // now is left alone: false, and nothing changes.
    private static bool UndoPutBack(PoolStateStore state, PoolService pool, LocalTaskService? tasks, PoolDecision decision, string author, DateTimeOffset at)
    {
        var id = decision.WorkItemId;
        if (IsRunning(state, id))
        {
            return false;
        }

        // A put-back made by an older build kept no record: its question holds the reason.
        var before = state.PutBackUndoOf(decision.Id)
            ?? new PutBackUndo(null, decision.Question.StartsWith(ParkedPrefix, StringComparison.Ordinal) ? decision.Question[ParkedPrefix.Length..] : decision.Question, 0, null);
        pool.Remove(id);
        if (before.Note is { } note)
        {
            if (tasks is not null && LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is { } task && task.Body.Contains(note, StringComparison.Ordinal))
            {
                tasks.Update(number, null, task.Body.Replace(note, string.Empty, StringComparison.Ordinal).TrimEnd(), author);
            }

            state.RemoveNote(id, note);
        }

        state.Revert(decision.Id, at);
        // The park as it stood: its stored code. An undo record from an older build has none, and then the reason is read once.
        state.Park(id, before.Category, before.Reason, at, ParkCodes.CodeOf(new ParkedTask(id, before.Category, before.Reason, at, before.Code)));
        state.SetFailures(id, before.Failures, at);
        state.SetParkReview(id, state.ParkReview(id) with { Held = true });
        return true;
    }
}
