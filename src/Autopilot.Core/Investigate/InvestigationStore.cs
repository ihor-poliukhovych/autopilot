using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Local;

namespace Autopilot.Core.Investigate;

/// <summary>
/// Keeps the report of a task's investigation in its run folder: <c>investigation.json</c> for the harness and the UI,
/// <c>investigation.md</c> for a person.
/// </summary>
public static class InvestigationStore
{
    public const string JsonName = "investigation.json";
    public const string MarkdownName = "investigation.md";

    /// <summary>Heading of the section that carries the derived task to the implementer.</summary>
    public const string BriefHeading = "## Task derived from the investigation";

    public sealed record Record(string TaskId, DateTimeOffset At, string TextHash, InvestigationReport Report);

    /// <summary>What the task page shows: the report as Markdown with its outcome, and whether the task text changed after it.</summary>
    public sealed record View(bool Enabled, bool IsQuestion, bool HasReport, string? Outcome, string? Markdown, DateTimeOffset? At, bool Stale);

    /// <summary>The view of a task's investigation. <paramref name="isQuestion"/> is true when triage called the task a question.</summary>
    public static View ViewOf(bool enabled, bool isQuestion, Record? record, WorkItem item) =>
        record is null
            ? new View(enabled, isQuestion, false, null, null, null, false)
            : new View(enabled, isQuestion, true, record.Report.Outcome switch
            {
                InvestigationOutcome.Close => "close",
                InvestigationOutcome.AgentReady => "agent-ready",
                _ => "needs-human",
            }, record.Report.ToMarkdown(), record.At, record.TextHash != TriageStore.TextHash(item));

    public static string JsonPath(string projectRoot, string id, string? dataFolder = null) =>
        Path.Combine(ProjectPaths.RunFolder(projectRoot, id, dataFolder), JsonName);

    public static async Task SaveAsync(string projectRoot, WorkItem item, InvestigationReport report, string? dataFolder, CancellationToken ct)
    {
        var folder = ProjectPaths.RunFolder(projectRoot, item.Id, dataFolder);
        Directory.CreateDirectory(folder);
        var record = new Record(item.Id, TimeProvider.System.GetUtcNow(), TriageStore.TextHash(item), report);
        await File.WriteAllTextAsync(Path.Combine(folder, JsonName), JsonSerializer.Serialize(record, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, MarkdownName), $"# Investigation: {item.Id} {item.Title}\n\n{report.ToMarkdown()}", ct).ConfigureAwait(false);
    }

    public static async Task<Record?> LoadAsync(string projectRoot, string id, string? dataFolder, CancellationToken ct)
    {
        var path = JsonPath(projectRoot, id, dataFolder);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Record>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), ConfigLoader.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The text without the section <see cref="WithBrief"/> added: from its heading to the next "## " heading or the end.</summary>
    public static string StripBrief(string body)
    {
        var start = body.IndexOf(BriefHeading, StringComparison.Ordinal);
        if (start < 0)
        {
            return body;
        }

        var next = body.IndexOf("\n## ", start + BriefHeading.Length, StringComparison.Ordinal);
        return (body[..start].TrimEnd() + (next < 0 ? string.Empty : body[next..])).TrimEnd();
    }

    /// <summary>
    /// The item as the implementer reads it: for a task whose investigation ended <c>agent-ready</c>, the brief is added to the
    /// text under <see cref="BriefHeading"/>. Only in memory; the tracker's text is not changed.
    /// </summary>
    public static WorkItem WithBrief(WorkItem item, Record? record)
    {
        if (record is not { Report: { Outcome: InvestigationOutcome.AgentReady } report }
            || string.IsNullOrWhiteSpace(report.Brief)
            || item.Body.Contains(BriefHeading, StringComparison.Ordinal))
        {
            return item;
        }

        return item with { Body = $"{item.Body.TrimEnd()}\n\n{BriefHeading}\n\n{report.Brief}\n" };
    }
}
