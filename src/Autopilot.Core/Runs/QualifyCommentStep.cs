using Autopilot.Core.Tasks;

namespace Autopilot.Core.Runs;

/// <summary>The result of the Comment Task step. <see cref="Error"/> is set when the comment was rejected or the step could not run.</summary>
public sealed record QualifyCommentResult(bool Posted, bool AlreadyPosted, string? Comment, string? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// Qualify step 3, Comment Task (task 576, slice 5). Writes the decision as one comment on the task, through the
/// existing <see cref="IWorkItemTracker.WriteAsync"/> only. A checker rejects an empty comment or one without a state
/// line before anything is posted. The state line carries the run id, so the tracker's own comments tell whether
/// this run already commented: running Qualify again posts nothing.
/// </summary>
public sealed class QualifyCommentStep(IWorkItemTracker tracker, PipelineRunStore store, QualifyDecideStep decide)
{
    public const string StateLinePrefix = "Autopilot state:";
    public const string Author = "autopilot";

    /// <summary>The state line for a run: its first line of the comment.</summary>
    public static string StateLine(string runId, QualifyOutcome outcome) =>
        $"{StateLinePrefix} {(outcome == QualifyOutcome.Qualified ? "qualified" : "needs-human")} (run {runId})";

    /// <summary>The comment for a decision: the state line, then the reason.</summary>
    public static string BuildComment(string runId, QualifyDecision decision) =>
        StateLine(runId, decision.Outcome) + "\n" + decision.Reason;

    /// <summary>Null when the comment may be posted, else why not.</summary>
    public static string? Check(string? comment)
    {
        if (string.IsNullOrWhiteSpace(comment))
        {
            return "The comment is empty.";
        }

        var hasStateLine = comment.Split('\n')
            .Any(l => l.TrimStart().StartsWith(StateLinePrefix, StringComparison.OrdinalIgnoreCase)
                && l.TrimStart()[StateLinePrefix.Length..].Trim().Length > 0);
        return hasStateLine ? null : $"The comment has no state line (a line that starts with '{StateLinePrefix}' and names the state).";
    }

    /// <summary>Posts the comment of the recorded decision. <paramref name="commentOverride"/> is for callers with their own text; it goes through the same checker.</summary>
    public async Task<QualifyCommentResult> RunAsync(string runId, CancellationToken ct, string? commentOverride = null)
    {
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        var decision = decide.RecordedDecision(runId);
        if (decision is null)
        {
            return new QualifyCommentResult(false, false, null, $"Run {runId} is {run.State} and has no recorded decision to comment.");
        }

        var comment = commentOverride ?? BuildComment(runId, decision);
        var problem = Check(comment);
        if (problem is not null)
        {
            return new QualifyCommentResult(false, false, comment, problem);
        }

        var stateLine = StateLine(runId, decision.Outcome);
        var items = await tracker.ReadAsync(ct);
        var item = items.FirstOrDefault(i => i.ExternalId == run.TaskId);
        if (item is null)
        {
            return new QualifyCommentResult(false, false, comment, $"Task {run.TaskId} was not found in {tracker.Name}.");
        }

        if ((item.Comments ?? []).Any(c => c.Text.Contains(stateLine, StringComparison.Ordinal)))
        {
            return new QualifyCommentResult(false, true, comment, null);
        }

        await tracker.WriteAsync(run.TaskId, new TrackerWrite(Comments: [new TrackerComment(Author, comment)]), ct);
        return new QualifyCommentResult(true, false, comment, null);
    }
}
