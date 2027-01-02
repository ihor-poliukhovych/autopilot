using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core.Local;

/// <summary>
/// Keeps triage outcomes in <c>.autopilot/out/triage/&lt;id&gt;.json</c> (for the harness) and
/// <c>&lt;id&gt;.md</c> (for a person). The pipeline reads the JSON back before implementing.
/// </summary>
public sealed class TriageStore(string projectRoot, string? dataFolder = null)
{
    public string Folder { get; } = ProjectPaths.TriageFolder(projectRoot, dataFolder);

    public string JsonPath(string id) => Path.Combine(Folder, ProjectPaths.SafeId(id) + ".json");

    public string MarkdownPath(string id) => Path.Combine(Folder, ProjectPaths.SafeId(id) + ".md");

    public async Task SaveAsync(WorkItem item, TriageResult result, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var record = new TriageRecord(item.Id, item.Title, TimeProvider.System.GetUtcNow(), result, TextHash(item), Prompts.TriagePromptVersion.Current, LabelHash(item));
        await File.WriteAllTextAsync(JsonPath(item.Id), JsonSerializer.Serialize(record, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(MarkdownPath(item.Id), ToMarkdown(item.Id, item.Title, result), ct).ConfigureAwait(false);
    }

    public string BasePath(string id) => Path.Combine(Folder, ProjectPaths.SafeId(id) + ".base");

    /// <summary>Remembers the base commit the code was read at when this item was triaged.</summary>
    public async Task SaveBaseCommitAsync(string id, string commit, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(BasePath(id), commit, ct).ConfigureAwait(false);
    }

    /// <summary>The base commit of the last triage, or null (no triage, or one from before this was kept).</summary>
    public async Task<string?> LoadBaseCommitAsync(string id, CancellationToken ct)
    {
        var path = BasePath(id);
        return File.Exists(path) ? (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).Trim() : null;
    }

    public async Task<TriageResult?> LoadAsync(string id, CancellationToken ct) =>
        (await LoadRecordAsync(id, ct).ConfigureAwait(false))?.Result;

    /// <summary>The stored record, with the hash of the text that was triaged, or null.</summary>
    public async Task<TriageRecord?> LoadRecordAsync(string id, CancellationToken ct)
    {
        var path = JsonPath(id);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return ReadRecord(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a stored record. A record without a risk counts as high risk, like an answer of triage without one: the enum's own
    /// default is low, which would let the missing rating pass as a harmless one.
    /// </summary>
    public static TriageRecord? ReadRecord(string json)
    {
        var record = JsonSerializer.Deserialize<TriageRecord>(json, ConfigLoader.JsonOptions);
        return record?.Result is { } result && !HasRisk(json) ? record with { Result = result with { Risk = RiskLevel.High } } : record;
    }

    private static bool HasRisk(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return document.RootElement.EnumerateObject()
            .Where(p => p.Name.Equals(nameof(TriageRecord.Result), StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
            .Any(p => p.Value.EnumerateObject().Any(r => r.Name.Equals(nameof(TriageResult.Risk), StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>SHA-256 (lower-case hex) of the title, a newline and the body: the text triage decided on.</summary>
    public static string TextHash(WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        // Notes the pool added below the marker are not part of the text a person wrote.
        var body = item.Body ?? string.Empty;
        var notes = body.IndexOf(Pool.PoolNotesWorkItemSource.Marker, StringComparison.Ordinal);
        // The Spec step writes its own section into the text; it is not what a person wrote, so it does not make triage stale.
        // The brief an investigation derived is added in memory for the implementer; it is not what a person wrote either.
        var written = Spec.SpecSection.Strip(Investigate.InvestigationStore.StripBrief(notes >= 0 ? body[..notes] : body));
        var text = (item.Title ?? string.Empty) + "\n" + written;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>The message of a stored triage that is stale because the labels changed (ADR 0212).</summary>
    public const string LabelsChangedDetail = "The labels of the task changed since it was triaged.";

    /// <summary>The reason recorded when the pool triages again because the labels changed (ADR 0212).</summary>
    public const string LabelsChangedWhy = "the task labels changed";

    /// <summary>
    /// SHA-256 (lower-case hex) of the item's labels, sorted and compared without case: the labels the triage was made with
    /// (ADR 0212). A needs-human triage whose labels changed is triaged again.
    /// </summary>
    public static string LabelHash(WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var labels = (item.Labels ?? []).Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', labels))));
    }

    public static string ToMarkdown(string id, string title, TriageResult result)
    {
        var text = new StringBuilder();
        text.AppendLine($"# Triage: {id} {title}");
        text.AppendLine();
        text.AppendLine($"- Label: **{Label(result.Label)}**");
        text.AppendLine($"- Risk: {result.Risk.ToString().ToLowerInvariant()}");
        if (result.Topic is not null)
        {
            text.AppendLine($"- Topic: {result.Topic}");
        }

        if (result.WritePaths is { Count: > 0 })
        {
            text.AppendLine($"- Expected write paths: {string.Join(", ", result.WritePaths)}");
        }

        text.AppendLine();
        text.AppendLine("## Reason");
        text.AppendLine();
        text.AppendLine(result.Reason);
        text.AppendLine();
        if (result.DetailedDescription is { } detail)
        {
            text.AppendLine($"## {Prompts.TriageDetailText.English.Title}");
            text.AppendLine();
            text.AppendLine(Prompts.TriageDetailText.Render(detail, Prompts.TriageDetailText.English));
            text.AppendLine();
        }

        if (result.AcceptanceTests is { Count: > 0 })
        {
            text.AppendLine("## Acceptance tests (from the person, unchanged)");
            text.AppendLine();
            foreach (var test in result.AcceptanceTests)
            {
                text.AppendLine($"- {test}");
            }

            text.AppendLine();
        }

        text.AppendLine("## Acceptance criteria (from triage)");
        text.AppendLine();
        if (result.AcceptanceCriteria.Count == 0)
        {
            text.AppendLine("(none)");
        }

        foreach (var criterion in result.AcceptanceCriteria)
        {
            text.AppendLine($"- {criterion}");
        }

        if (result.Label == TriageLabel.NeedsHuman)
        {
            text.AppendLine();
            text.AppendLine("A person needs to decide this item. Edit the task file and run triage again.");
        }

        return text.ToString();
    }

    public static string Label(TriageLabel label) => label == TriageLabel.AgentReady ? "agent-ready" : "needs-human";

    /// <summary>What <c>&lt;id&gt;.json</c> holds. TextHash and PromptVersion are null in records written before they existed.</summary>
    public sealed record TriageRecord(string Id, string Title, DateTimeOffset TriagedAt, TriageResult Result, string? TextHash = null, string? PromptVersion = null, string? LabelHash = null);
}
