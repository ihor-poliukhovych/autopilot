using Autopilot.Core.Config;

namespace Autopilot.Core.Models;

/// <summary>
/// Picks the model and effort of a role. Order, most specific first: task labels, pool settings, project
/// settings, built-in default. A level that sets nothing falls through; a level that sets an unknown model or an
/// invalid effort is skipped and the value is reported in <see cref="ResolvedRole.Problems"/>.
/// </summary>
public static class ModelResolver
{
    public static IReadOnlyList<ResolvedRole> ResolveAll(AutopilotConfig config, IEnumerable<string>? taskLabels = null, KnownModels? known = null) =>
        [.. Enum.GetValues<ModelRole>().Select(role => Resolve(config, role, taskLabels, known))];

    public static ResolvedRole Resolve(AutopilotConfig config, ModelRole role, IEnumerable<string>? taskLabels = null, KnownModels? known = null, CliModelSelection? cli = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        known ??= KnownModels.Default;
        var problems = new List<string>();
        var task = TaskOverrides.FromLabels(taskLabels, known);
        problems.AddRange(task.Problems);

        var pool = config.Pool;
        var projectModel = FirstSet(RoleModel(config, role), config.Model);
        var poolModel = role == ModelRole.Master ? FirstSet(pool?.Master?.Model, pool?.Model) : pool?.Model;

        var (model, modelSource) = Pick(
            [(cli?.Model, SettingSource.Cli), (task.Model, SettingSource.Task), (poolModel, SettingSource.Pool), (projectModel, SettingSource.Project)],
            value => known.IsKnown(value),
            (value, source) => $"{SourceName(source)} model \"{value}\" for {role} is unknown and was skipped. Known models: {string.Join(", ", known.Ids)}.",
            known.DefaultFor(role).Model,
            problems);

        var (effort, effortSource) = Pick(
            [(cli?.Effort, SettingSource.Cli), (task.Effort, SettingSource.Task), (pool?.Effort, SettingSource.Pool), (config.Effort, SettingSource.Project)],
            EffortLevels.IsValid,
            (value, source) => $"{SourceName(source)} effort \"{value}\" for {role} is invalid and was skipped. Use one of: {string.Join(", ", EffortLevels.All)}.",
            known.DefaultFor(role).Effort,
            problems);

        return new ResolvedRole(role, model, modelSource, effort, effortSource, problems);
    }

    public static string SourceName(SettingSource source) => source switch
    {
        SettingSource.Cli => "cli",
        SettingSource.Task => "task",
        SettingSource.Pool => "pool",
        SettingSource.Project => "project",
        _ => "default",
    };

    private static string? RoleModel(AutopilotConfig config, ModelRole role) => role switch
    {
        ModelRole.Triage => config.Roles?.Triage?.Model,
        ModelRole.Implementer => config.Roles?.Implementer?.Model,
        ModelRole.Reviewer => config.Roles?.Reviewer?.Model,
        _ => null,
    };

    private static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static (string Value, SettingSource Source) Pick(
        (string? Value, SettingSource Source)[] levels,
        Func<string?, bool> isValid,
        Func<string, SettingSource, string> problem,
        string fallback,
        List<string> problems)
    {
        foreach (var (value, source) in levels)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            // Task problems were already reported when the labels were read.
            if (isValid(value.Trim()))
            {
                return (value.Trim(), source);
            }

            if (source is not (SettingSource.Task or SettingSource.Cli))
            {
                problems.Add(problem(value, source));
            }
        }

        return (fallback, SettingSource.Default);
    }
}
