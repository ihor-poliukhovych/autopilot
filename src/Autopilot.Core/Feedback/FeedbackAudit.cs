using System.Text.Json;
using Autopilot.Core.Redaction;

namespace Autopilot.Core.Feedback;

/// <summary>One audit record per confirmed send. Holds no report text and no token, only the hash of what was sent.</summary>
public sealed record FeedbackAuditEntry(string ReportId, DateTimeOffset At, string Kind, string TextSha256, bool Ok, string Message, string? TokenEnv);

/// <summary>An append-only JSON-lines file next to the reports. Also the source of the send rate limit.</summary>
public sealed class FeedbackAudit(string folder)
{
    public const int MaxSendsPerHour = 5;
    public const int MaxPreviewsPerHour = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string FilePath => Path.Combine(folder, "audit.jsonl");

    public void Record(FeedbackAuditEntry entry)
    {
        Directory.CreateDirectory(folder);
        var safe = entry with { Message = SecretRedactor.Redact(entry.Message) };
        File.AppendAllText(FilePath, JsonSerializer.Serialize(safe, Json) + Environment.NewLine);
    }

    public IReadOnlyList<FeedbackAuditEntry> List() =>
        !File.Exists(FilePath)
            ? []
            : File.ReadLines(FilePath)
                .Where(l => l.Length > 0)
                .Select(l => JsonSerializer.Deserialize<FeedbackAuditEntry>(l, Json))
                .OfType<FeedbackAuditEntry>()
                .ToList();

    public int SendsInLastHour(DateTimeOffset now) => List().Count(e => e.At > now.AddHours(-1));
}
