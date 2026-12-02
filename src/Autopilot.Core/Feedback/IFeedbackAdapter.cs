namespace Autopilot.Core.Feedback;

/// <summary>
/// Sends a confirmed report to a tracker. This is the seam of item 307; the CLI only calls it from confirm,
/// never from add. The CLI checks that the variable named by <c>--token-env</c> is set and records the name in the
/// audit; the adapter reads the token from that variable itself, so the token never passes through the request.
/// Implementations must not print or log the token they read from their environment variable.
/// </summary>
public interface IFeedbackAdapter
{
    Task<FeedbackSendResult> SendAsync(FeedbackSendRequest request, CancellationToken ct);
}

/// <summary>
/// What the adapter gets. <paramref name="TokenEnv"/> is the NAME of the environment variable that holds the tracker
/// token, never its value; the adapter reads the variable itself.
/// </summary>
public sealed record FeedbackSendRequest(string Kind, string Title, string Text, int? Task, string? External, string? TokenEnv = null);

public sealed record FeedbackSendResult(bool Ok, string Message, FeedbackCreated? Created = null);
