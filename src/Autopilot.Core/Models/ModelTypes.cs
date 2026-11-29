namespace Autopilot.Core.Models;

/// <summary>The roles a model and effort are chosen for. Master is the pool master.</summary>
public enum ModelRole
{
    Triage,
    Implementer,
    Reviewer,
    Master,
}

/// <summary>Where a resolved value came from, most specific first.</summary>
public enum SettingSource
{
    Task,
    Pool,
    Project,
    Default,
}

public static class EffortLevels
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";

    public static IReadOnlyList<string> All { get; } = [Low, Medium, High];

    public static bool IsValid(string? value) => value is not null && All.Contains(value, StringComparer.Ordinal);
}

/// <summary>The model and effort of one role and where each came from. <see cref="Problems"/> lists rejected values.</summary>
public sealed record ResolvedRole(
    ModelRole Role,
    string Model,
    SettingSource ModelSource,
    string Effort,
    SettingSource EffortSource,
    IReadOnlyList<string> Problems);
