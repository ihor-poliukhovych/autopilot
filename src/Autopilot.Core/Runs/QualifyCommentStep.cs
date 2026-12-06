using Autopilot.Core.Redaction;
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
/// line before anything is posted. Each post is recorded in the run's event log, keyed by the decision it
/// carried, so running Qualify again posts nothing even when the connector returns no comments. A comment that
/// holds a secret-looking string (judged by <see cref="SecretRedactor"/>) is rejected too.
/// Limit: the comments the Read step records come from <see cref="TrackerItem.Comments"/>; the existing file connector
/// fills none, so with it the run records no comments (a fake connector in the tests supplies them). Reading comments
/// from a real connector needs access it does not have yet and is left to a later task. If the process dies
/// between the write and the record, a retry can post once more (the write cannot be made atomic with the log).
/// </summary>
public sealed class QualifyCommentStep(IWorkItemTracker tracker, PipelineRunStore store, QualifyDecideStep decide)
{
    public const string StateLinePrefix = "Autopilot state:";
    public const string Author = "autopilot";
    private const string PostedPrefix = "comment-posted: decision ";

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
        if (!hasStateLine)
        {
            return $"The comment has no state line (a line that starts with '{StateLinePrefix}' and names the state).";
        }

        // The project's own redactor decides what looks like a secret. Only its secret markers count: paths, hosts
        // and e-mail addresses are masked by it too, but a task comment may name them.
        var redacted = SecretRedactor.Redact(comment);
        string[] secretMarkers = [SecretRedactor.Token, SecretRedactor.PrivateKey, SecretRedactor.Secret,
            SecretRedactor.ConnectionString, SecretRedactor.Credentials, SecretRedactor.Unprocessable];
        return secretMarkers.Any(m => redacted.Contains(m, StringComparison.Ordinal))
            ? "The comment contains a secret-looking string (token, key, password or connection string)."
            : null;
    }

    /// <summary>Posts the comment of the recorded decision. <paramref name="commentOverride"/> is for callers with their own text; it goes through the same checker.</summary>
    public async Task<QualifyCommentResult> RunAsync(string runId, CancellationToken ct, string? commentOverride = null, DateTimeOffset? at = null)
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

        // The run's own event log is the record of what was posted: the connector may return no comments at all
        // (the file connector does not), and the state line text alone cannot tell two decisions apart. The key is
        // the id of the decision's event, so a new decision after NeedsHuman gets its own comment.
        var decisionEvent = decide.LatestDecisionEvent(runId)!;
        var marker = PostedPrefix + decisionEvent.Id;
        if (store.Events(runId).Any(e => e.Note == marker))
        {
            return new QualifyCommentResult(false, true, comment, null);
        }

        var items = await tracker.ReadAsync(ct);
        var item = items.FirstOrDefault(i => i.ExternalId == run.TaskId);
        if (item is null)
        {
            return new QualifyCommentResult(false, false, comment, $"Task {run.TaskId} was not found in {tracker.Name}.");
        }

        await tracker.WriteAsync(run.TaskId, new TrackerWrite(Comments: [new TrackerComment(Author, comment)]), ct);
        store.Annotate(runId, at ?? DateTimeOffset.UtcNow, marker);
        return new QualifyCommentResult(true, false, comment, null);
    }
}
