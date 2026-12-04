using System.Text.Json;

namespace Autopilot.Core.Evals;

/// <summary>One case of an earlier report.json: its id, split and pass rate (null when nothing was graded).</summary>
public sealed record EvalBaselineCase(string Id, string Split, double? PassRate);

/// <summary>An earlier <c>report.json</c>, read for the "Baseline" section. It only reports; it never changes the exit code.</summary>
public sealed record EvalBaseline(IReadOnlyList<EvalBaselineCase> Cases)
{
    public static async Task<EvalBaseline> LoadAsync(string path, CancellationToken ct)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Cannot read the baseline report \"{path}\": {ex.Message}", ex);
        }

        return Parse(text, path);
    }

    public static EvalBaseline Parse(string json, string source = "baseline")
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("cases", out var cases)
                || cases.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"The baseline \"{source}\" is not an eval report.json: it has no \"cases\" list.");
            }

            var list = new List<EvalBaselineCase>();
            foreach (var c in cases.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var split = c.TryGetProperty("split", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : EvalCaseLoader.TuneSplit;
                double? rate = c.TryGetProperty("passRate", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
                list.Add(new EvalBaselineCase(id.GetString()!, split, rate));
            }

            return new EvalBaseline(list);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The baseline \"{source}\" is not valid JSON: {ex.Message}", ex);
        }
    }
}
