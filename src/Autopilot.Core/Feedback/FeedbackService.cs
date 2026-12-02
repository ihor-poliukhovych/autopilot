using Autopilot.Core.Redaction;

namespace Autopilot.Core.Feedback;

/// <summary>
/// Preview and confirm. <see cref="Preview"/> redacts, stores and sends nothing. <see cref="ConfirmAsync"/> sends the stored
/// text only when every sent field still matches the hash made at preview and the size cap holds.
/// </summary>
public sealed class FeedbackService(FeedbackStore store, IFeedbackAdapter? adapter)
{
    public FeedbackReport Preview(string? kind, string? title, string? body, int? task, string? external,
        IEnumerable<FeedbackComposer.Attachment>? attachments, DateTimeOffset now)
    {
        var (cleanTitle, text) = FeedbackComposer.Compose(kind, title, body, task, external, attachments);
        var cleanKind = kind!.Trim().ToLowerInvariant();
        return store.Save(new FeedbackReport
        {
            Id = FeedbackStore.IdOf(text, now),
            Status = FeedbackStatus.Previewed,
            Kind = cleanKind,
            Title = cleanTitle,
            Text = text,
            TextSha256 = FeedbackComposer.Sha256(text),
            PreviewSha256 = FeedbackComposer.PreviewHash(cleanKind, cleanTitle, task, external, text),
            Task = task,
            External = external,
            CreatedAt = now,
        });
    }

    /// <summary>Throws <see cref="FeedbackException"/> unless the stored report may be sent as it is.</summary>
    public static void Verify(FeedbackReport report)
    {
        if (report.Status == FeedbackStatus.Sent)
        {
            throw new FeedbackException($"Report {report.Id} was already sent. Make a new preview to send again.");
        }

        if (FeedbackComposer.PreviewHash(report.Kind, report.Title, report.Task, report.External, report.Text) != report.PreviewSha256)
        {
            throw new FeedbackException($"Report {report.Id} was edited after the preview. Run 'autopilot feedback add' again to get a new preview.");
        }

        if (report.Title.Length > FeedbackComposer.MaxTitleChars)
        {
            throw new FeedbackException($"The title is {report.Title.Length} characters; the limit is {FeedbackComposer.MaxTitleChars}.");
        }

        if (report.Text.Length > FeedbackComposer.MaxTextChars)
        {
            throw new FeedbackException($"The report is {report.Text.Length} characters; the limit is {FeedbackComposer.MaxTextChars}.");
        }
    }

    /// <summary>
    /// Sends the stored report and stores the outcome. <paramref name="tokenEnv"/> is a variable NAME. The adapter's
    /// answer is redacted before it is stored.
    /// </summary>
    public async Task<FeedbackReport> ConfirmAsync(string id, string? tokenEnv, CancellationToken ct)
    {
        var report = store.Get(id) ?? throw new FeedbackException($"There is no report \"{id}\". Run 'autopilot feedback add' first.");
        Verify(report);
        if (adapter is null)
        {
            throw new FeedbackException("No feedback adapter is configured, so nothing can be sent.");
        }

        FeedbackSendResult result;
        try
        {
            result = await adapter.SendAsync(new FeedbackSendRequest(report.Kind, report.Title, report.Text, report.Task, report.External, tokenEnv), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new FeedbackSendResult(false, "The adapter failed: " + ex.GetType().Name);
        }

        var created = result.Created is { } c
            ? new FeedbackCreated(SecretRedactor.Redact(c.Kind), SecretRedactor.Redact(c.Id), c.Url is null ? null : SecretRedactor.Redact(c.Url))
            : null;
        return store.Save(report with
        {
            Status = result.Ok ? FeedbackStatus.Sent : FeedbackStatus.Failed,
            AdapterResult = new FeedbackAdapterResult(result.Ok, SecretRedactor.Redact(result.Message)),
            Created = created,
        });
    }
}

/// <summary>Records what it was asked to send and sends nothing anywhere. For tests and for a missing tracker.</summary>
public sealed class FakeFeedbackAdapter : IFeedbackAdapter
{
    public List<FeedbackSendRequest> Calls { get; } = [];

    public FeedbackSendResult Result { get; set; } = new(true, "Accepted by the fake adapter.", new FeedbackCreated("issue", "FAKE-1", null));

    public Task<FeedbackSendResult> SendAsync(FeedbackSendRequest request, CancellationToken ct)
    {
        Calls.Add(request);
        return Task.FromResult(Result);
    }
}
