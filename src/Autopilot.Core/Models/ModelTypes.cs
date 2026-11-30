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
    Cli,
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

/// <summary>The <c>--model</c> and <c>--effort</c> flags of one command. They rank above task labels.</summary>
public sealed record CliModelSelection(string? Model, string? Effort)
{
    public static CliModelSelection None { get; } = new(null, null);

    public bool IsEmpty => string.IsNullOrWhiteSpace(Model) && string.IsNullOrWhiteSpace(Effort);

    /// <summary>The problem with the flag values, naming the valid ones, or null when both are fine or not given.</summary>
    public static string? Validate(string? model, string? effort, KnownModels? known = null)
    {
        known ??= KnownModels.Default;
        if (!string.IsNullOrWhiteSpace(model) && !known.IsKnown(model.Trim()))
        {
            return $"--model \"{model}\" is not a known model. Valid values: {string.Join(", ", known.Ids)}.";
        }

        if (!string.IsNullOrWhiteSpace(effort) && !EffortLevels.IsValid(effort.Trim().ToLowerInvariant()))
        {
            return $"--effort \"{effort}\" is not a valid effort. Valid values: {string.Join(", ", EffortLevels.All)}.";
        }

        return null;
    }

    /// <summary>Checks the values and returns them trimmed (effort lower case). Throws <see cref="ArgumentException"/> with the message of <see cref="Validate"/>.</summary>
    public static CliModelSelection Parse(string? model, string? effort, KnownModels? known = null)
    {
        if (Validate(model, effort, known) is { } problem)
        {
            throw new ArgumentException(problem);
        }

        return new CliModelSelection(
            string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            string.IsNullOrWhiteSpace(effort) ? null : effort.Trim().ToLowerInvariant());
    }
}

/// <summary>The model and effort of one role and where each came from. <see cref="Problems"/> lists rejected values.</summary>
public sealed record ResolvedRole(
    ModelRole Role,
    string Model,
    SettingSource ModelSource,
    string Effort,
    SettingSource EffortSource,
    IReadOnlyList<string> Problems);
