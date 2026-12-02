namespace Autopilot.Core.PullRequests;

/// <summary>A pull request in a tracker: the repository and its number.</summary>
public readonly record struct PrRef(string Repository, int Number);

public enum PrState { Open, Merged, Abandoned }

public enum PrCheckStatus { Pending, Passed, Failed }

/// <summary>One comment under a pull request. <see cref="Id"/> is unique within the pull request.</summary>
public sealed record PrComment(string Id, string Author, string Text);

/// <summary>A reviewer's vote: 10 approved, 5 approved with suggestions, 0 none, -5 waiting for the author, -10 rejected.</summary>
public sealed record PrVote(string Reviewer, int Value);

/// <summary>One check of a pull request. <see cref="RunId"/> changes when the check runs again, so a new failure is a new run.</summary>
public sealed record PrCheck(string Name, string RunId, PrCheckStatus Status);

public sealed record PrSnapshot(
    PrState State,
    IReadOnlyList<PrComment> Comments,
    IReadOnlyList<PrVote> Votes,
    IReadOnlyList<PrCheck> Checks);

public enum PrNoticeKind { NewComment, VoteChanged, CheckFailed, LimitReached, Ended }

/// <summary>What the watcher tells a person. <see cref="AsksPerson"/> marks a notice that waits for an answer.</summary>
public sealed record PrNotice(PrNoticeKind Kind, string Message, bool AsksPerson);

/// <summary>
/// What the pull request watcher needs from a tracker (D-074). It reads, and it tells a person. It has no way to push,
/// mark a pull request ready or merge it: the watcher cannot do what the interface does not offer. Azure DevOps comes
/// first; tests use a fake.
/// </summary>
public interface IPrTracker
{
    Task<PrSnapshot> GetSnapshotAsync(PrRef pr, CancellationToken ct);

    /// <summary>Tells a person. It must not write a comment under the pull request, or the watcher would read its own notice.</summary>
    Task NotifyAsync(PrRef pr, PrNotice notice, CancellationToken ct);
}

/// <summary>What was spent under a pull request so far, in USD (the API-price equivalent the agent CLI reports).</summary>
public interface IPrWatchSpend
{
    decimal SpentUsd(PrRef pr);
}
