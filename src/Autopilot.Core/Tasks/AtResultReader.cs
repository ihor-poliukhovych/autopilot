using System.Text.Json;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tasks;

/// <summary>Stored per-AT results with the run they come from: its time and whether that run was published.</summary>
public sealed record StoredAtResults(IReadOnlyList<AtResult> Results, DateTimeOffset At, bool Published);

/// <summary>Reads the per-AT results stored with a published run (<c>evidence.json</c>) and prints them as plain text.</summary>
public static class AtResultReader
{
    /// <summary>File of the results of a refused run, in the task's run folder.</summary>
    public const string RefusedFileName = "refused-at-results.json";

    /// <summary>The newest stored results (published or refused); empty when there is no run, no file or no AT results.</summary>
    public static IReadOnlyList<AtResult> Read(string projectRoot, string workItemId, string? dataFolder) =>
        ReadNewest(projectRoot, workItemId, dataFolder)?.Results ?? [];

    /// <summary>
    /// The newest stored results of the task with the run they come from: the published run's <c>evidence.json</c> or the
    /// refused run's file, whichever was written last. Null when neither holds results.
    /// </summary>
    public static StoredAtResults? ReadNewest(string projectRoot, string workItemId, string? dataFolder)
    {
        try
        {
            var folder = ProjectPaths.RunFolder(projectRoot, workItemId, dataFolder);
            StoredAtResults? published = null;
            var evidence = Path.Combine(folder, "evidence.json");
            if (File.Exists(evidence) && Parse(File.ReadAllText(evidence)) is { Count: > 0 } fromEvidence)
            {
                published = new StoredAtResults(fromEvidence, new DateTimeOffset(File.GetLastWriteTimeUtc(evidence), TimeSpan.Zero), true);
            }

            StoredAtResults? refused = null;
            var refusedFile = Path.Combine(folder, RefusedFileName);
            if (File.Exists(refusedFile))
            {
                var text = File.ReadAllText(refusedFile);
                using var document = JsonDocument.Parse(text);
                var at = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("at", out var a) && a.TryGetDateTimeOffset(out var when)
                    ? when : new DateTimeOffset(File.GetLastWriteTimeUtc(refusedFile), TimeSpan.Zero);
                if (Parse(text) is { Count: > 0 } fromRefused)
                {
                    refused = new StoredAtResults(fromRefused, at, false);
                }
            }

            return (published, refused) switch
            {
                (null, _) => refused,
                (_, null) => published,
                _ => refused.At >= published.At ? refused : published,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Stores the results of a run that the gate or the publisher refused. Nothing is written without results.</summary>
    public static void WriteRefused(string runFolder, IReadOnlyList<AtResult>? results, DateTimeOffset at)
    {
        if (results is not { Count: > 0 })
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(runFolder);
            var body = new { at, published = false, acceptanceTestResults = results.Select(r => new { acceptanceTest = r.AcceptanceTest, status = AtResult.StatusText(r.Status), detail = r.Detail }) };
            File.WriteAllText(Path.Combine(runFolder, RefusedFileName), JsonSerializer.Serialize(body));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The results are only shown on the page; a failed write must not change the verdict.
        }
    }

    /// <summary>Stores the results when the publisher refused the change for a failed or not covered acceptance test.</summary>
    public static bool WriteRefusedIfBlocked(string runFolder, Evidence? evidence, DateTimeOffset at)
    {
        if (evidence is null || Local.LocalPublisher.BlockingResults(evidence).Count == 0)
        {
            return false;
        }

        WriteRefused(runFolder, evidence.AcceptanceTestResults, at);
        return true;
    }

    public static IReadOnlyList<AtResult> Parse(string evidenceJson)
    {
        using var document = JsonDocument.Parse(evidenceJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var list = document.RootElement.EnumerateObject()
            .FirstOrDefault(p => p.NameEquals("acceptanceTestResults") || string.Equals(p.Name, "AcceptanceTestResults", StringComparison.OrdinalIgnoreCase));
        if (list.Value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<AtResult>();
        foreach (var item in list.Value.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
        {
            string? Text(string name) => item.EnumerateObject()
                .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
            var statusElement = item.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, "status", StringComparison.OrdinalIgnoreCase)).Value;
            var status = statusElement.ValueKind switch
            {
                JsonValueKind.Number when statusElement.TryGetInt32(out var n) && Enum.IsDefined(typeof(AtStatus), n) => (AtStatus)n,
                JsonValueKind.String => ParseStatus(statusElement.GetString()),
                _ => AtStatus.NotCovered,
            };
            results.Add(new AtResult(Text("acceptanceTest") ?? string.Empty, status, Text("detail")));
        }

        return results;
    }

    private static AtStatus ParseStatus(string? text) =>
        (text ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "passed" => AtStatus.Passed,
            "failed" => AtStatus.Failed,
            "manual" => AtStatus.Manual,
            _ => AtStatus.NotCovered,
        };

    /// <summary>One line per AT: <c>  - [status] text (test: name)</c>; manual shows the reason.</summary>
    public static IEnumerable<string> Lines(IReadOnlyList<AtResult> results) =>
        results.Select(r =>
        {
            var label = r.Status == AtStatus.Manual ? "reason" : "test";
            var detail = string.IsNullOrWhiteSpace(r.Detail) ? string.Empty : $" ({label}: {r.Detail})";
            return $"  - [{AtResult.StatusText(r.Status)}] {r.AcceptanceTest}{detail}";
        });
}
