using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Redaction;

namespace Autopilot.Core.Feedback;

/// <summary>
/// Builds the redacted text of a report with <see cref="SecretRedactor"/>, the redactor the UI uses for its error
/// reports, and enforces the size cap. Redaction runs on the title, the body and every attachment before anything
/// is stored or shown.
/// </summary>
public static partial class FeedbackComposer
{
    public const int MaxTextChars = 20_000;
    public const int MaxTitleChars = 200;

    /// <summary>Only the end of a long attachment is kept (the end of a log is the useful part).</summary>
    public const int MaxAttachmentChars = 6_000;

    public const int MaxAttachmentFiles = 5;

    public static readonly string[] Kinds = ["bug", "idea", "question"];

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>Hash over every field that is sent. Each field is length-prefixed so fields cannot shift into each other.</summary>
    public static string PreviewHash(string kind, string title, int? task, string? external, string text)
    {
        var sb = new StringBuilder();
        foreach (var part in new[] { kind, title, task?.ToString(System.Globalization.CultureInfo.InvariantCulture), external, text })
        {
            sb.Append(part is null ? "-" : part.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + part).Append('\n');
        }

        return Sha256(sb.ToString());
    }

    /// <summary>Name and contents of one attachment, before redaction.</summary>
    public sealed record Attachment(string Name, string Content);

    public static (string Title, string Text) Compose(string? kind, string? title, string? body, int? task, string? external, IEnumerable<Attachment>? attachments)
    {
        var k = (kind ?? string.Empty).Trim().ToLowerInvariant();
        if (!Kinds.Contains(k))
        {
            throw new FeedbackException("The kind must be bug, idea or question.");
        }

        var cleanTitle = SecretRedactor.Redact(title).Trim().ReplaceLineEndings(" ");
        if (cleanTitle.Length == 0)
        {
            throw new FeedbackException("Give the report a title.");
        }

        if (cleanTitle.Length > MaxTitleChars)
        {
            throw new FeedbackException($"The title is {cleanTitle.Length} characters; the limit is {MaxTitleChars}.");
        }

        var cleanBody = SecretRedactor.Redact(body).Trim();
        if (cleanBody.Length == 0)
        {
            throw new FeedbackException("The body is empty. Describe what happened or what you want.");
        }

        if (external is not null && !ExternalPattern().IsMatch(external))
        {
            throw new FeedbackException("--external must look like <system>:<id>, for example github:123.");
        }

        if (external is not null && SecretRedactor.Redact(external) != external)
        {
            throw new FeedbackException("--external looks like it contains a secret. Use only the system name and the item id.");
        }

        if (task is < 1)
        {
            throw new FeedbackException("--task must be a task number of 1 or more.");
        }

        var text = new StringBuilder().Append('[').Append(k).Append("] ").AppendLine(cleanTitle).AppendLine().AppendLine(cleanBody);
        if (task is { } n)
        {
            text.AppendLine().Append("Task: #").Append(n).AppendLine();
        }

        if (external is not null)
        {
            text.Append("External: ").AppendLine(SecretRedactor.Redact(external));
        }

        foreach (var attachment in attachments ?? [])
        {
            // Redact the whole content first, then cut: a cut before redaction can drop the BEGIN line of a key.
            var redacted = SecretRedactor.Redact(attachment.Content);
            var content = redacted.Length > MaxAttachmentChars
                ? "...[cut]\n" + redacted[^MaxAttachmentChars..]
                : redacted;
            text.AppendLine().Append("--- Attachment: ").Append(SecretRedactor.Redact(attachment.Name)).AppendLine(" ---")
                .AppendLine(content.TrimEnd());
        }

        var result = text.ToString().TrimEnd();
        if (result.Length > MaxTextChars)
        {
            throw new FeedbackException($"The report is {result.Length} characters after redaction; the limit is {MaxTextChars}. Shorten the body or attach less.");
        }

        return (cleanTitle, result);
    }

    [GeneratedRegex(@"^[A-Za-z][\w.-]{0,39}:[^\s:]{1,100}$")]
    private static partial Regex ExternalPattern();
}
