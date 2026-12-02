namespace Autopilot.Core.Feedback;

public static class FeedbackStatus
{
    /// <summary>Stored and shown, nothing sent.</summary>
    public const string Previewed = "previewed";

    public const string Sent = "sent";
    public const string Failed = "failed";
}

/// <summary>What the adapter answered for a send.</summary>
public sealed record FeedbackAdapterResult(bool Ok, string Message);

/// <summary>The issue or task a confirmed send created.</summary>
public sealed record FeedbackCreated(string Kind, string Id, string? Url);

/// <summary>
/// A stored report. <see cref="Text"/> is the redacted text exactly as it would be sent; the original text is never stored.
/// <see cref="TextSha256"/> lets confirm prove the stored text is the one that was previewed.
/// </summary>
public sealed record FeedbackReport
{
    public required string Id { get; init; }

    public required string Status { get; init; }

    public required string Kind { get; init; }

    public required string Title { get; init; }

    public required string Text { get; init; }

    public required string TextSha256 { get; init; }

    /// <summary>Hash over Kind, Title, Task, External and Text, set at preview. Confirm recomputes it.</summary>
    public required string PreviewSha256 { get; init; }

    public int? Task { get; init; }

    public string? External { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public FeedbackAdapterResult? AdapterResult { get; init; }

    public FeedbackCreated? Created { get; init; }
}

/// <summary>A report that cannot be made or found; the message is safe to print.</summary>
public sealed class FeedbackException(string message) : Exception(message);
