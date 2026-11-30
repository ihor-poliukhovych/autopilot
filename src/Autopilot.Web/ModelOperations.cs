using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Models;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>
/// Model and effort change. For project and pool: null leaves a value, an empty text clears it. For a task the
/// labels model:/effort: are written, and an empty text removes them.
/// </summary>
public sealed record ModelChangeBody(string? Model, string? Effort, string? Triage = null, string? Implementer = null, string? Reviewer = null, string? Master = null);

/// <summary>One role with the value the resolver picks and where it comes from.</summary>
public sealed record RoleModelView(string Role, string Model, string ModelSource, string Effort, string EffortSource, string? ConfiguredModel);

/// <summary>The settings of one level (project, pool or task) and the resolved role values (D-resolver, task 314).</summary>
public sealed record ModelSettingsView(
    string Level,
    string? Model,
    string? Effort,
    IReadOnlyList<RoleModelView> Roles,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> KnownModels,
    IReadOnlyList<string> Efforts);

/// <summary>
/// Reads and writes the model and effort of the project, the pool and a task. Every resolved value comes from
/// <see cref="ModelResolver"/>; this class only reads the settings, checks the input and writes the settings or labels.
/// </summary>
public sealed class ModelOperations
{
    public ModelSettingsView Project(ProjectScope scope)
    {
        var config = scope.Settings.Read().Config;
        return View("project", config, config.Model, config.Effort, null);
    }

    public ModelSettingsView Pool(ProjectScope scope)
    {
        var config = scope.Settings.Read().Config;
        return View("pool", config, config.Pool?.Model, config.Pool?.Effort, null);
    }

    public ModelSettingsView ForTask(ProjectScope scope, int number)
    {
        var config = scope.Settings.Read().Config;
        var labels = LocalTasks(scope).Get(number)?.Labels ?? throw new NotFoundException($"There is no task {number}.");
        var overrides = TaskOverrides.FromLabels(labels, KnownModels.Default);
        return View("task", config, overrides.Model, overrides.Effort, labels);
    }

    public ModelSettingsView SaveProject(ProjectScope scope, ModelChangeBody body)
    {
        var problems = Check(body.Model, body.Effort, "model", "effort");
        foreach (var (key, value) in new[] { ("roles.triage.model", body.Triage), ("roles.implementer.model", body.Implementer), ("roles.reviewer.model", body.Reviewer), ("pool.master.model", body.Master) })
        {
            if (!string.IsNullOrWhiteSpace(value) && ModelIds.Problem(key, value.Trim()) is { } problem)
            {
                problems.Add(problem);
            }
        }

        Refuse(problems);
        var change = new JsonObject();
        Set(change, "model", body.Model);
        Set(change, "effort", body.Effort, lower: true);
        var roles = new JsonObject();
        foreach (var (name, value) in new[] { ("triage", body.Triage), ("implementer", body.Implementer), ("reviewer", body.Reviewer) })
        {
            if (value is not null)
            {
                roles[name] = new JsonObject { ["model"] = ModelValue(value) };
            }
        }

        if (roles.Count > 0) { change["roles"] = roles; }
        if (body.Master is not null) { change["pool"] = new JsonObject { ["master"] = new JsonObject { ["model"] = ModelValue(body.Master) } }; }
        if (change.Count > 0) { scope.Settings.Save(change); }
        return Project(scope);
    }

    public ModelSettingsView SavePool(ProjectScope scope, ModelChangeBody body)
    {
        Refuse(Check(body.Model, body.Effort, "pool.model", "pool.effort"));
        var pool = new JsonObject();
        Set(pool, "model", body.Model);
        Set(pool, "effort", body.Effort, lower: true);
        if (pool.Count > 0) { scope.Settings.Save(new JsonObject { ["pool"] = pool }); }
        return Pool(scope);
    }

    /// <summary>Writes the model: and effort: labels of a task, replacing every existing label of the same kind.</summary>
    public ModelSettingsView SaveTask(ProjectScope scope, int number, ModelChangeBody body)
    {
        Refuse(Check(body.Model, body.Effort, "model", "effort"));
        var tasks = LocalTasks(scope);
        var current = tasks.Get(number)?.Labels ?? throw new NotFoundException($"There is no task {number}.");
        var remove = new List<string>();
        var add = new List<string>();
        Replace(TaskOverrides.ModelPrefix, body.Model, CanonicalModel);
        Replace(TaskOverrides.EffortPrefix, body.Effort, v => v.ToLowerInvariant());
        tasks.ChangeLabels(number, add, remove);
        return ForTask(scope, number);

        void Replace(string prefix, string? value, Func<string, string>? normalize)
        {
            if (value is null)
            {
                return;
            }

            remove.AddRange(current.Where(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrWhiteSpace(value))
            {
                var text = value.Trim();
                add.Add(prefix + (normalize is null ? text : normalize(text)));
            }
        }
    }

    private static ModelSettingsView View(string level, AutopilotConfig config, string? model, string? effort, IEnumerable<string>? taskLabels)
    {
        var resolved = ModelResolver.ResolveAll(config, taskLabels);
        var roles = resolved.Select(r => new RoleModelView(
            r.Role.ToString().ToLowerInvariant(), r.Model, ModelResolver.SourceName(r.ModelSource), r.Effort, ModelResolver.SourceName(r.EffortSource), Configured(config, r.Role)));
        return new ModelSettingsView(level, model, effort, [.. roles], [.. resolved.SelectMany(r => r.Problems).Distinct(StringComparer.Ordinal)],
            KnownModels.Default.Ids, EffortLevels.All);
    }

    private static string? Configured(AutopilotConfig config, ModelRole role) => role switch
    {
        ModelRole.Triage => config.Roles?.Triage?.Model,
        ModelRole.Implementer => config.Roles?.Implementer?.Model,
        ModelRole.Reviewer => config.Roles?.Reviewer?.Model,
        _ => config.Pool?.Master?.Model,
    };

    private static List<string> Check(string? model, string? effort, string modelName, string effortName)
    {
        var problems = new List<string>();
        var known = KnownModels.Default;
        if (!string.IsNullOrWhiteSpace(model) && !known.IsKnown(model))
        {
            problems.Add($"{modelName} \"{model}\" is not a known model. Use one of: {string.Join(", ", known.Ids)}, or leave it empty to clear it.");
        }

        if (!string.IsNullOrWhiteSpace(effort) && !EffortLevels.IsValid(effort.Trim().ToLowerInvariant()))
        {
            problems.Add($"{effortName} \"{effort}\" is not a valid effort. Use one of: {string.Join(", ", EffortLevels.All)}, or leave it empty to clear it.");
        }

        return problems;
    }

    private static void Refuse(List<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new SettingsInvalidException(problems);
        }
    }

    private static JsonNode? Value(string? value) => string.IsNullOrWhiteSpace(value) ? null : JsonValue.Create(value.Trim());

    /// <summary>A known model is stored with the id exactly as the known list spells it; IsKnown ignores case.</summary>
    private static string CanonicalModel(string value) =>
        KnownModels.Default.Ids.FirstOrDefault(id => string.Equals(id, value.Trim(), StringComparison.OrdinalIgnoreCase)) ?? value.Trim();

    private static JsonNode? ModelValue(string? value) => string.IsNullOrWhiteSpace(value) ? null : JsonValue.Create(CanonicalModel(value));

    private static void Set(JsonObject target, string key, string? value, bool lower = false)
    {
        if (value is not null)
        {
            target[key] = lower ? Value(value.ToLowerInvariant()) : ModelValue(value);
        }
    }

    private static LocalTaskService LocalTasks(ProjectScope scope) =>
        scope.LocalTasks ?? throw new ConflictException("The tasks of this project live in its tracker; change their labels there.");
}
