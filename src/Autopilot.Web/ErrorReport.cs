using Autopilot.Core.Redaction;

namespace Autopilot.Web;

/// <summary>
/// Receives an error report after the person has seen the redacted text, edited it and confirmed it.
/// The text is already redacted when it arrives. A host can register its own sink (for example one that files an issue).
/// </summary>
public interface IErrorReportSink
{
    Task SubmitAsync(string confirmedText, CancellationToken cancellationToken = default);
}

/// <summary>The default sink: it does nothing and makes no network call.</summary>
public sealed class NoOpErrorReportSink : IErrorReportSink
{
    public Task SubmitAsync(string confirmedText, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed record ErrorReportPreviewBody(string? Details);

public sealed record ErrorReportConfirmBody(string? Text, bool Confirmed);

/// <summary>The redacted text exactly as it would be handed on.</summary>
public sealed record ErrorReportPreview(string Text);

public sealed record ErrorReportConfirmed(string Text, bool HandedOn);

/// <summary>Error-report mode of the feedback form: preview the redacted text, then hand it on only after an explicit confirm.</summary>
public static class ErrorReport
{
    public static ErrorReportPreview Preview(ErrorReportPreviewBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var text = SecretRedactor.RedactReport(body.Details).Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("Paste the error details first.");
        }

        return new ErrorReportPreview(text);
    }

    /// <summary>Redacts the confirmed text again (the person may have typed a secret while editing) and hands it to the sink.</summary>
    public static async Task<ErrorReportConfirmed> ConfirmAsync(ErrorReportConfirmBody body, IErrorReportSink sink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(sink);
        if (!body.Confirmed)
        {
            throw new ArgumentException("Confirm the error report first: send { \"confirmed\": true } with the text you checked.");
        }

        var text = SecretRedactor.RedactReport(body.Text).Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("The error report is empty.");
        }

        await sink.SubmitAsync(text, cancellationToken);
        return new ErrorReportConfirmed(text, true);
    }
}
