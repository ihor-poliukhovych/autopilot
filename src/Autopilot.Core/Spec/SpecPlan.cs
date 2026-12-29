using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;

namespace Autopilot.Core.Spec;

/// <summary>Whether the Spec step runs for a task, and why not when it does not.</summary>
public sealed record SpecPlan(bool IsUi, bool HasMockup, bool Run, string? SkipReason)
{
    /// <summary>A person can ask for a Spec on any task with this label. A UI task gets one without it.</summary>
    public const string SpecLabel = "spec";

    public static SpecPlan For(SpecConfig config, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(item);
        if (!config.Enabled)
        {
            return new SpecPlan(false, false, false, "the Spec step is off for this project (spec.enabled)");
        }

        var ui = UiTaskDetector.IsUiTask(config, item.Title, item.Body, item.Labels);
        var has = SpecSection.HasMockup(item.Body, item.Labels, item.Images is { Count: > 0 });
        if (ui)
        {
            return has
                ? new SpecPlan(true, true, false, "the task already has a mockup")
                : new SpecPlan(true, false, true, null);
        }

        var asked = item.Labels.Any(l => string.Equals(l.Trim(), SpecLabel, StringComparison.OrdinalIgnoreCase));
        if (asked && SpecSection.Extract(item.Body) is null)
        {
            return new SpecPlan(false, has, true, null);
        }

        return new SpecPlan(false, has, false, asked ? "the task already has a Spec" : "not a UI task");
    }
}

/// <summary>What the Spec agent answered, read and checked.</summary>
public static class SpecResult
{
    /// <summary>Whether the agent says it wrote the mockup.</summary>
    public static bool MockupWritten(JsonElement json) =>
        json.TryGetProperty("mockupWritten", out var w) && w.ValueKind == JsonValueKind.True;

    /// <summary>Reads the agent's JSON. Requirements are required; a mockup is required when <paramref name="needsMockup"/>.</summary>
    public static SpecContent Parse(JsonElement json, bool needsMockup, string mockupPath, out bool mockupWritten)
    {
        mockupWritten = MockupWritten(json);
        var requirements = Strings(json, "requirements");
        if (requirements.Count == 0)
        {
            throw new InvalidOperationException("The Spec step returned no requirements.");
        }

        if (needsMockup && !mockupWritten)
        {
            throw new InvalidOperationException("The Spec step wrote no mockup for a UI task.");
        }

        var decisions = new List<SpecDecision>();
        if (json.TryGetProperty("decisions", out var d) && d.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in d.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var q = Str(item, "question");
                var a = Str(item, "answer");
                if (q.Length > 0 && a.Length > 0)
                {
                    decisions.Add(new SpecDecision(q, a));
                }
            }
        }

        return new SpecContent(requirements, Strings(json, "uxAndUi"), mockupWritten ? mockupPath : null, decisions);
    }

    private static string Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty).Trim() : string.Empty;

    private static List<string> Strings(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0)]
            : [];
}

/// <summary>The check of the mockup file the agent wrote: one self-contained HTML page.</summary>
public static partial class SpecMockup
{
    public const int MaxBytes = 300 * 1024;

    [GeneratedRegex(@"(?:\b(?:src|href)\s*=\s*[""']?\s*(?:https?:)?//|url\(\s*[""']?\s*(?:https?:)?//|@import\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex External();

    /// <summary>Null when the file is fine, otherwise what is wrong with it.</summary>
    public static string? Check(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "the mockup file is empty";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(html) > MaxBytes)
        {
            return $"the mockup file is larger than {MaxBytes / 1024} KB";
        }

        if (!html.Contains("<html", StringComparison.OrdinalIgnoreCase) && !html.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase))
        {
            return "the mockup file is not an HTML page";
        }

        return External().IsMatch(html) ? "the mockup file loads something from another address; it must be one self-contained file" : null;
    }
}
