using System.Globalization;
using Autopilot.Core.Config;

namespace Autopilot.Core.Gate;

/// <summary>Optional pool-level overrides of the two gate size limits. Null means "use the project value".</summary>
public sealed record PoolGateLimits(int? MaxFilesChanged = null, int? MaxSourceLinesChanged = null);

/// <summary>The two gate size limits.</summary>
public enum GateLimit
{
    Files,
    SourceLines,
}

/// <summary>The effective gate size limits and where each one came from.</summary>
public sealed record EffectiveGateLimits(
    int MaxFilesChanged,
    int MaxSourceLinesChanged,
    bool MaxFilesChangedFromPool,
    bool MaxSourceLinesChangedFromPool)
{
    /// <summary>"task label", "pool setting", "project setting", "preset NAME" or "default".</summary>
    public string FilesSource { get; init; } = GateLimitResolver.DefaultSource;

    public string SourceLinesSource { get; init; } = GateLimitResolver.DefaultSource;

    /// <summary>The slice multiplier applied to the limits that do not come from a task label.</summary>
    public int Multiplier { get; init; } = 1;

    /// <summary>Labels that were ignored because their value is not a positive whole number.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>One effective limit as shown to a person: "40 of 40 files (preset normal)".</summary>
public sealed record GateLimitLine(string Name, int Used, int Limit, string Source)
{
    public string Text => $"{Used.ToString(CultureInfo.InvariantCulture)} of {Limit.ToString(CultureInfo.InvariantCulture)} {Name} ({Source})";
}

/// <summary>
/// The only place that works out the gate size limits. Per limit: the task's label, then the explicit project value,
/// then the preset (gate.preset), then the built-in default. Task body text is never read.
/// </summary>
public static class GateLimitResolver
{
    public const string TaskSource = "task label";
    public const string PoolSource = "pool setting";
    public const string ProjectSource = "project setting";
    public const string DefaultSource = "default";
    public const string FilesLabel = "gate:files=";
    public const string SourceLinesLabel = "gate:source=";

    /// <summary>
    /// Resolves each limit on its own. <paramref name="labels"/> are the task's labels; <paramref name="slices"/>
    /// multiplies the limits of a task with a slice plan (up to gate.maxSliceMultiplier). A label limit is the whole
    /// limit of the task and is not multiplied. Non-positive pool and project values are ignored.
    /// </summary>
    public static EffectiveGateLimits Resolve(
        PoolGateLimits? pool, GateConfig? project, IEnumerable<string>? labels = null, int slices = 1)
    {
        var warnings = new List<string>();
        var known = labels?.ToList() ?? [];
        var multiplier = Math.Max(1, Math.Min(slices, Math.Max(1, project?.MaxSliceMultiplier ?? 1)));
        var files = Pick(GateLimit.Files, FromLabels(known, FilesLabel, warnings), pool?.MaxFilesChanged, project, multiplier);
        var lines = Pick(GateLimit.SourceLines, FromLabels(known, SourceLinesLabel, warnings), pool?.MaxSourceLinesChanged, project, multiplier);
        return new EffectiveGateLimits(files.Value, lines.Value, files.Source == PoolSource, lines.Source == PoolSource)
        {
            FilesSource = files.Source,
            SourceLinesSource = lines.Source,
            Multiplier = multiplier,
            Warnings = warnings,
        };
    }

    /// <summary>The project's own value of a limit, before labels and slices: set value, else preset, else default.</summary>
    public static int ProjectValue(GateConfig gate, GateLimit limit)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return Configured(gate, limit) ?? Baseline(gate, limit).Value;
    }

    /// <summary>What applies when the project does not set the limit: the preset's value, else the built-in default.</summary>
    public static (int Value, string Source) Baseline(GateConfig gate, GateLimit limit)
    {
        ArgumentNullException.ThrowIfNull(gate);
        var preset = GatePreset.Find(gate, gate.Preset);
        var values = preset ?? new GatePreset();
        var value = limit == GateLimit.Files ? values.MaxFilesChanged : values.MaxSourceLinesChanged;
        return (value, preset is null ? DefaultSource : $"preset {gate.Preset!.Trim()}");
    }

    /// <summary>Removes set values that equal what applies without them, so only real project settings stay.</summary>
    public static GateConfig DropRedundant(GateConfig gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        int? Keep(GateLimit limit) => Configured(gate, limit) is { } set && set != Baseline(gate, limit).Value ? set : null;
        return gate with
        {
            ConfiguredMaxFilesChanged = Keep(GateLimit.Files),
            ConfiguredMaxSourceLinesChanged = Keep(GateLimit.SourceLines),
        };
    }

    private static int? Configured(GateConfig gate, GateLimit limit) =>
        limit == GateLimit.Files ? gate.ConfiguredMaxFilesChanged : gate.ConfiguredMaxSourceLinesChanged;

    private static (int Value, string Source) Pick(GateLimit limit, int? label, int? pool, GateConfig? project, int multiplier)
    {
        if (label is { } own)
            return (own, TaskSource);

        (int Value, string Source) picked;
        var gate = project ?? new GateConfig();
        var baseline = Baseline(gate, limit);
        if (pool is > 0)
            picked = (pool.Value, PoolSource);
        else if (Configured(gate, limit) is { } set && set > 0)
            picked = (set, set == baseline.Value ? baseline.Source : ProjectSource);
        else
            picked = baseline;

        return ((int)Math.Min(int.MaxValue, (long)picked.Value * multiplier), picked.Source);
    }

    private static int? FromLabels(IReadOnlyList<string> labels, string prefix, List<string> warnings)
    {
        int? found = null;
        foreach (var label in labels.Select(l => l?.Trim() ?? string.Empty).Where(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (int.TryParse(label[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0)
                found ??= value;
            else
                warnings.Add($"Label '{label}' ignored: the value must be a whole number greater than 0.");
        }

        return found;
    }
}
