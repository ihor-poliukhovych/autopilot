using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Spec;

/// <summary>Reads the hook log of the latest Spec agent run for a refused Write.</summary>
public static partial class SpecHookLog
{
    [GeneratedRegex(@"^(\d+)-spec$", RegexOptions.CultureInvariant)]
    private static partial Regex SpecRunFolder();

    /// <summary>The deny reason of the first refused Write of the latest Spec run in <paramref name="runFolder"/>, or null.</summary>
    public static string? RefusedWrite(string runFolder)
    {
        try
        {
            if (!Directory.Exists(runFolder))
            {
                return null;
            }

            var latest = Directory.EnumerateDirectories(runFolder)
                .Select(d => (Dir: d, Match: SpecRunFolder().Match(Path.GetFileName(d))))
                .Where(x => x.Match.Success)
                .OrderByDescending(x => int.Parse(x.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                .Select(x => x.Dir)
                .FirstOrDefault();
            var file = latest is null ? null : Path.Combine(latest, "hook-log.jsonl");
            if (file is null || !File.Exists(file))
            {
                return null;
            }

            foreach (var line in File.ReadAllLines(file))
            {
                try
                {
                    using var entry = JsonDocument.Parse(line);
                    var root = entry.RootElement;
                    string? Get(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (Get("tool") == "Write" && Get("decision") == "deny")
                    {
                        return Get("reason") is { Length: > 0 } reason ? reason : "no reason logged";
                    }
                }
                catch (JsonException)
                {
                    // A line cut off when the run was killed.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The hook log is a diagnostic copy; a file that cannot be read just shows no hook lines.
        }

        return null;
    }
}
