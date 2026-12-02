using System.Text.RegularExpressions;
using Autopilot.Core.Config;

namespace Autopilot.Core.Spec;

/// <summary>What the Spec tab of the task panel shows: the kind of task, whether it has a mockup, and the parts of the "## Spec" section.</summary>
public sealed record SpecSummary(
    bool IsUi,
    bool HasMockup,
    bool NoMockupLabel,
    bool HasSpec,
    string? Mockup,
    IReadOnlyList<string> Requirements,
    IReadOnlyList<string> UxAndUi,
    IReadOnlyList<SpecDecision> Decisions)
{
    public static SpecSummary Of(SpecConfig config, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(item);
        var plan = SpecPlan.For(config, item);
        var parts = SpecSection.Parts(item.Body);
        var hasSpec = SpecSection.Extract(item.Body) is not null;
        var mockup = parts.TryGetValue("Mockup", out var m) ? Regex.Match(m, @"docs/[^\s)\]]+\.html").Value : string.Empty;
        return new SpecSummary(
            plan.IsUi,
            plan.HasMockup,
            SpecSection.HasNoMockupLabel(item.Labels),
            hasSpec,
            mockup.Length > 0 ? mockup : null,
            Bullets(parts, "Requirements"),
            Bullets(parts, "UX and UI"),
            [.. Bullets(parts, "Decided by Autopilot").Select(Decision).Where(d => d is not null).Select(d => d!)]);
    }

    private static List<string> Bullets(IReadOnlyDictionary<string, string> parts, string name) =>
        parts.TryGetValue(name, out var text)
            ? [.. text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("- ", StringComparison.Ordinal)).Select(l => l[2..].Trim()).Where(l => l.Length > 0 && l != "None.")]
            : [];

    private static SpecDecision? Decision(string line)
    {
        var m = Regex.Match(line, @"^Question:\s*(.*?)\s+Answer:\s*(.*)$", RegexOptions.Singleline);
        return m.Success ? new SpecDecision(m.Groups[1].Value, m.Groups[2].Value) : null;
    }
}
