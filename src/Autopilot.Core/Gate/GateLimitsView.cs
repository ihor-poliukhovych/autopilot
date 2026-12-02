using System.Globalization;
using Autopilot.Core.Config;

namespace Autopilot.Core.Gate;

/// <summary>One effective limit as shown to a person: "40 of 40 files" and where the limit came from.</summary>
public sealed record GateLimitLine(string Name, int Used, int Limit, string Source)
{
    public string Text => $"{Used.ToString(CultureInfo.InvariantCulture)} of {Limit.ToString(CultureInfo.InvariantCulture)} {Name} (limit from {Source})";
}

public static class GateLimitsView
{
    public const string TaskSource = "task override";
    public const string ProjectSource = "project setting";

    /// <summary>The source of a limit: the task's own line, the project's preset, or the project value.</summary>
    public static string SourceOf(bool fromTask, GateConfig gate)
    {
        if (fromTask)
            return TaskSource;
        if (!string.IsNullOrWhiteSpace(gate.Preset) && GatePreset.Find(gate, gate.Preset) is not null)
            return $"preset {gate.Preset}";
        return ProjectSource;
    }

    public static IReadOnlyList<GateLimitLine> Build(
        GateConfig gate, EffectiveGateLimits limits, TaskGateOverride? task, int sourceFiles, int sourceLines, int testLines)
    {
        var lines = new List<GateLimitLine>
        {
            new("files", sourceFiles, limits.MaxFilesChanged, SourceOf(limits.MaxFilesChangedFromTask, gate)),
            new("source lines", sourceLines, limits.MaxSourceLinesChanged, SourceOf(limits.MaxSourceLinesChangedFromTask, gate)),
        };
        if (task?.MaxTestLinesChanged is > 0 and var taskTests)
            lines.Add(new("test lines", testLines, taskTests, TaskSource));
        else if (gate.MaxTestLinesChanged is > 0 and var projectTests)
            lines.Add(new("test lines", testLines, projectTests, SourceOf(false, gate)));
        return lines;
    }
}
