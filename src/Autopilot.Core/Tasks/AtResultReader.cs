using System.Text.Json;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tasks;

/// <summary>Reads the per-AT results stored with a published run (<c>evidence.json</c>) and prints them as plain text.</summary>
public static class AtResultReader
{
    /// <summary>The results of the task's last published run; empty when there is no run, no file or no AT results.</summary>
    public static IReadOnlyList<AtResult> Read(string projectRoot, string workItemId, string? dataFolder)
    {
        try
        {
            var file = Path.Combine(ProjectPaths.RunFolder(projectRoot, workItemId, dataFolder), "evidence.json");
            return File.Exists(file) ? Parse(File.ReadAllText(file)) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return [];
        }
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
