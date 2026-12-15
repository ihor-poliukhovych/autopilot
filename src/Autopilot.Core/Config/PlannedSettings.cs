using System.Reflection;
using System.Text.Json.Serialization;

namespace Autopilot.Core.Config;

/// <summary>The settings marked <see cref="PlannedSettingAttribute"/>: stored and checked, but nothing acts on them yet (ADR 0186).</summary>
public static class PlannedSettings
{
    private static readonly Lazy<IReadOnlyList<string>> All = new(() =>
    {
        var paths = new List<string>();
        Walk(typeof(AutopilotConfig), "", [], paths);
        return paths;
    });

    /// <summary>The paths in autopilot.json of the planned settings, for example <c>trust</c> or <c>pool.integration.finalPr</c>.</summary>
    public static IReadOnlyList<string> Paths => All.Value;

    private static void Walk(Type type, string prefix, HashSet<Type> visiting, List<string> paths)
    {
        if (!visiting.Add(type))
        {
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || property.SetMethod is null
                || property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            var path = prefix + JsonName(property);
            if (property.GetCustomAttribute<PlannedSettingAttribute>() is not null)
            {
                paths.Add(path);
            }

            var element = property.PropertyType.IsGenericType ? property.PropertyType.GetGenericArguments()[^1] : property.PropertyType;
            if (element.IsClass && element != typeof(string) && element.Assembly == typeof(AutopilotConfig).Assembly)
            {
                Walk(element, path + (property.PropertyType.IsGenericType ? "[]." : "."), visiting, paths);
            }
        }

        visiting.Remove(type);
    }

    /// <summary>The key of a property in autopilot.json: its <c>JsonPropertyName</c>, else the camelCase name.</summary>
    public static string JsonName(PropertyInfo property) =>
        property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
}
