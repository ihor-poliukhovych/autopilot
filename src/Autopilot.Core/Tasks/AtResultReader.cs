using System.Text.Json;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tasks;

/// <summary>Stored per-AT results with the run they come from: its time and whether that run was published.</summary>
/// <param name="NotPublished">True for an unpublished run that was not refused for its results: its publish was cancelled or failed for another reason.</param>
public sealed record StoredAtResults(IReadOnlyList<AtResult> Results, DateTimeOffset At, bool Published, bool NotPublished = false);

/// <summary>
/// The per-AT results stored in a task's run folder: of the published run (<c>evidence.json</c>, written by the publisher) and of
/// the last run that the gate or the publisher refused (<see cref="RefusedFileName"/>, written here). Reads them and prints them as plain text.
/// </summary>
public static class AtResultReader
{
    /// <summary>File of the results of a refused run, in the task's run folder.</summary>
    public const string RefusedFileName = "refused-at-results.json";

    /// <summary>The newest stored results (published or refused); empty when there is no run, no file or no AT results.</summary>
    public static IReadOnlyList<AtResult> Read(string projectRoot, string workItemId, string? dataFolder) =>
        ReadNewest(projectRoot, workItemId, dataFolder)?.Results ?? [];

    /// <summary>
    /// The newest stored results of the task with the run they come from: the published run's <c>evidence.json</c> or the
    /// refused run's file, whichever was written last. Null when neither holds results. One file that cannot be read does not
    /// hide the other.
    /// </summary>
    public static StoredAtResults? ReadNewest(string projectRoot, string workItemId, string? dataFolder)
    {
        var published = ReadStored(projectRoot, workItemId, dataFolder, "evidence.json", true);
        var refused = ReadStored(projectRoot, workItemId, dataFolder, RefusedFileName, false);
        return published is null || refused?.At >= published.At ? refused : published;
    }

    /// <summary>The results in <c>evidence.json</c> only, for a reader outside that is not told about refused runs.</summary>
    public static IReadOnlyList<AtResult> ReadPublished(string projectRoot, string workItemId, string? dataFolder) =>
        ReadStored(projectRoot, workItemId, dataFolder, "evidence.json", true)?.Results ?? [];

    private static StoredAtResults? ReadStored(string projectRoot, string workItemId, string? dataFolder, string fileName, bool published)
    {
        try
        {
            var file = Path.Combine(ProjectPaths.RunFolder(projectRoot, workItemId, dataFolder), fileName);
            if (!File.Exists(file))
            {
                return null;
            }

            var text = File.ReadAllText(file);
            return Parse(text) is { Count: > 0 } results
                ? new StoredAtResults(results, (published ? null : StoredTime(text)) ?? new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero), published, !published && StoredNotPublished(text))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            // The results are only shown: a file that cannot be read counts as no results.
            return null;
        }
    }

    private static DateTimeOffset? StoredTime(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var when) ? when : null;
    }

    private static bool StoredNotPublished(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("notPublished", out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// Stores the results of a run that was not published. Nothing is written without results.
    /// <paramref name="at"/> is compared with the file time of <c>evidence.json</c>, so it must come from the real clock.
    /// <paramref name="notPublished"/> is true when the run was not refused for its results: its publish threw (cancelled, network)
    /// or the publisher failed without a failed or not covered acceptance test.
    /// </summary>
    public static void WriteRefused(string runFolder, IReadOnlyList<AtResult>? results, DateTimeOffset at, bool notPublished = false)
    {
        if (results is not { Count: > 0 })
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(runFolder);
            var body = new { at, published = false, notPublished, acceptanceTestResults = results.Select(r => new { acceptanceTest = r.AcceptanceTest, status = AtResult.StatusText(r.Status), detail = r.Detail }) };
            var file = Path.Combine(runFolder, RefusedFileName);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(body));
            File.Move(file + ".tmp", file, overwrite: true); // the page reads while a run writes
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The results are only shown on the page; a failed write must not change the verdict.
        }
    }

    /// <summary>Removes the results of a refused run once a later publish succeeded: they are no longer the newest.</summary>
    public static void ClearRefused(string runFolder)
    {
        try
        {
            File.Delete(Path.Combine(runFolder, RefusedFileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The results are only shown on the page; the change is published all the same.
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
