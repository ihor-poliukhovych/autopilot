namespace Autopilot.Core.Models;

/// <summary>Model and effort a task asks for with the labels <c>model:&lt;id&gt;</c> and <c>effort:&lt;level&gt;</c>.</summary>
public sealed record TaskOverrides(string? Model, string? Effort, IReadOnlyList<string> Problems)
{
    public const string ModelPrefix = "model:";
    public const string EffortPrefix = "effort:";

    public static TaskOverrides None { get; } = new(null, null, []);

    /// <summary>
    /// Reads the labels. The first valid label of each kind wins. An unknown model, an invalid effort or a
    /// second, different label is not used and is listed in <see cref="Problems"/>.
    /// </summary>
    public static TaskOverrides FromLabels(IEnumerable<string>? labels, KnownModels known)
    {
        ArgumentNullException.ThrowIfNull(known);
        string? model = null;
        string? effort = null;
        var problems = new List<string>();
        foreach (var raw in labels ?? [])
        {
            var label = raw?.Trim() ?? string.Empty;
            if (label.StartsWith(ModelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = label[ModelPrefix.Length..].Trim();
                if (!known.IsKnown(value))
                {
                    problems.Add($"label \"{label}\": unknown model \"{value}\". Known models: {string.Join(", ", known.Ids)}.");
                }
                else if (model is not null)
                {
                    problems.Add($"label \"{label}\" ignored: the task already asks for model {model}.");
                }
                else
                {
                    model = value;
                }
            }
            else if (label.StartsWith(EffortPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = label[EffortPrefix.Length..].Trim().ToLowerInvariant();
                if (!EffortLevels.IsValid(value))
                {
                    problems.Add($"label \"{label}\": invalid effort \"{value}\". Use one of: {string.Join(", ", EffortLevels.All)}.");
                }
                else if (effort is not null)
                {
                    problems.Add($"label \"{label}\" ignored: the task already asks for effort {effort}.");
                }
                else
                {
                    effort = value;
                }
            }
        }

        return new TaskOverrides(model, effort, problems);
    }
}
