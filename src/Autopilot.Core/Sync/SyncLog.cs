using System.Globalization;
using System.Text.Json;

namespace Autopilot.Core.Sync;

/// <summary>One line of the delivery log: what was sent for which task, and how it went.</summary>
public sealed record SyncLogEntry(
    string Event,
    int? TaskNumber,
    string? ExternalId,
    int? ExitCode,
    DateTimeOffset Time,
    string Result,
    int Attempts,
    string? Error,
    string IdempotencyKey,
    string? DisplayNumber = null);

/// <summary>Reads the last deliveries of the sync command from the outbox. The command's output and the payload text are never shown.</summary>
public static class SyncLog
{
    public const string Delivered = "delivered";
    public const string Pending = "pending";
    public const string Failing = "failing";

    /// <summary>The last <paramref name="limit"/> deliveries, newest first. The time is the delivery, else the creation.</summary>
    /// <remarks>With <paramref name="tasks"/> each entry gets the number the project shows for its task (ADR 0132).</remarks>
    public static IReadOnlyList<SyncLogEntry> Last(SyncOutbox outbox, int limit = 20, Autopilot.Core.Tasks.LocalTaskService? tasks = null) =>
        outbox.All()
            .Select(Entry)
            .OrderByDescending(e => e.Time)
            .Take(Math.Max(1, limit))
            .Select(e => e.TaskNumber is { } n
                ? e with { DisplayNumber = (tasks?.Get(n) is { } task ? tasks.DisplayNumber(task) : null) ?? n.ToString(CultureInfo.InvariantCulture) }
                : e)
            .ToList();

    public static SyncLogEntry Entry(OutboxItem item)
    {
        string syncEvent = "?";
        int? number = null;
        string? externalId = null;
        try
        {
            using var doc = JsonDocument.Parse(item.Payload);
            var root = doc.RootElement;
            syncEvent = root.TryGetProperty("event", out var e) ? e.GetString() ?? "?" : "?";
            number = root.TryGetProperty("taskNumber", out var n) && n.TryGetInt32(out var value) ? value : null;
            externalId = root.TryGetProperty("externalId", out var x) ? x.GetString() : null;
        }
        catch (JsonException)
        {
            // An item whose payload cannot be read still shows, with unknown event and task.
        }

        var result = item.Delivered ? Delivered : item.Attempts > 0 ? Failing : Pending;
        return new SyncLogEntry(syncEvent, number, externalId, item.LastExitCode, item.DeliveredAt ?? item.CreatedAt, result,
            item.Attempts, item.LastError, item.IdempotencyKey);
    }

    /// <summary>Plain text for the terminal: a header and one row per delivery.</summary>
    public static string Format(IReadOnlyList<SyncLogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return "No sync deliveries yet.";
        }

        var lines = new List<string> { "TIME (UTC)           EVENT         TASK  EXIT  RESULT" };
        foreach (var e in entries)
        {
            var shown = e.DisplayNumber ?? e.TaskNumber?.ToString(CultureInfo.InvariantCulture);
            var task = shown is null ? "-" : "#" + shown;
            var exit = e.ExitCode is { } code ? code.ToString(CultureInfo.InvariantCulture) : "-";
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{e.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss}  {e.Event,-12}  {task,-5} {exit,-5} {e.Result}");
            if (e.Result != Delivered && !string.IsNullOrWhiteSpace(e.Error))
            {
                line += " (" + e.Error.ReplaceLineEndings(" ") + ")";
            }

            lines.Add(line);
        }

        return string.Join(Environment.NewLine, lines);
    }
}
