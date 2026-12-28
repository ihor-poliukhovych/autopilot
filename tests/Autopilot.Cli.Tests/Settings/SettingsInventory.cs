using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json.Serialization;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests.Settings;

/// <summary>One stored setting: its path in autopilot.json, its property, and the types whose code reads it.</summary>
internal sealed record SettingEntry(string Path, Type Owner, PropertyInfo Property, string? PlannedReason, IReadOnlyList<string> ReadBy)
{
    public bool IsPlanned => PlannedReason is not null;

    public bool IsContainer => SettingsInventory.NestedType(Property.PropertyType) is not null;
}

/// <summary>
/// Every property of <see cref="AutopilotConfig"/> and of the records below it, with the types whose compiled code calls its getter
/// (ADR 0186). Reading the compiled code (not the text) means a property named like another one is not mistaken for it. The
/// settings records themselves, the config loader (which only validates) and the pages that copy every field do not count as readers.
/// </summary>
internal static class SettingsInventory
{
    private static readonly string[] NotReaders =
    [
        "ConfigLoader", "ProjectDraft", "KnowledgeSystemPages",
        "ProjectBasicsValidator", "KnowledgeValidator", "IntakeValidator", "SyncValidator", "PoolValidator", "ModelValidator",
        "GateValidator", "AgentRolesValidator", "VerifyValidator", "ReviewValidator", "McpValidator", "EnvironmentValidator",
    ];

    /// <summary>Members the compiler writes for a record: they touch every property and read none of them for a behaviour.</summary>
    private static readonly string[] RecordPlumbing = ["PrintMembers", "Equals", "GetHashCode", "ToString", "Deconstruct", "<Clone>$"];

    private static readonly Lazy<IReadOnlyList<SettingEntry>> Cache = new(Build);

    public static IReadOnlyList<SettingEntry> All => Cache.Value;

    public static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (folder.EnumerateFiles("*.slnx").Any())
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No solution file above " + AppContext.BaseDirectory);
    }

    public static Type? NestedType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsGenericType)
        {
            type = type.GetGenericArguments()[^1];
        }

        return type.IsClass && type != typeof(string) && type.Assembly == typeof(AutopilotConfig).Assembly
            && !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null
            ? type
            : null;
    }

    private static IReadOnlyList<SettingEntry> Build()
    {
        var entries = new List<(string Path, Type Owner, PropertyInfo Property)>();
        Walk(typeof(AutopilotConfig), "", [], entries);

        var settingsTypes = entries.Select(e => e.Owner).Append(typeof(AutopilotConfig)).ToHashSet();
        var getters = entries.GroupBy(e => (GetterOf(e.Property).Module, GetterOf(e.Property).MetadataToken)).ToDictionary(g => g.Key, g => g.Select(e => e.Path).ToList());
        var readers = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        foreach (var assembly in LoadAssemblies())
        {
            foreach (var type in TypesOf(assembly))
            {
                var top = type;
                while (top.DeclaringType is not null)
                {
                    top = top.DeclaringType;
                }

                if (NotReaders.Contains(top.Name, StringComparer.Ordinal))
                {
                    continue;
                }

                var isSettingsType = settingsTypes.Contains(top);

                foreach (var method in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OfType<MethodBase>())
                {
                    if (isSettingsType && (method.IsConstructor || RecordPlumbing.Contains(method.Name, StringComparer.Ordinal)))
                    {
                        continue;
                    }

                    foreach (var (module, token) in CalledMethods(method))
                    {
                        if (getters.TryGetValue((module, token), out var paths))
                        {
                            foreach (var path in paths)
                            {
                                if (!readers.TryGetValue(path, out var set))
                                {
                                    readers[path] = set = new SortedSet<string>(StringComparer.Ordinal);
                                }

                                set.Add(top.FullName ?? top.Name);
                            }
                        }
                    }
                }
            }
        }

        return [.. entries.Select(e => new SettingEntry(
            e.Path, e.Owner, e.Property,
            e.Property.GetCustomAttribute<PlannedSettingAttribute>()?.Reason,
            readers.TryGetValue(e.Path, out var set) ? [.. set] : []))];
    }

    /// <summary>A stored key that is read through another property: <c>remote</c> is <c>RemoteSetting</c> in the file and <c>Remote</c> in the code.</summary>
    private static readonly Dictionary<string, string> ReadThrough = new(StringComparer.Ordinal) { ["RemoteSetting"] = "Remote" };

    private static MethodInfo GetterOf(PropertyInfo property) =>
        (ReadThrough.TryGetValue(property.Name, out var other) ? property.DeclaringType!.GetProperty(other)! : property).GetMethod!;

    private static void Walk(Type type, string prefix, HashSet<Type> path, List<(string, Type, PropertyInfo)> entries)
    {
        if (!path.Add(type))
        {
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (property.GetIndexParameters().Length > 0 || property.SetMethod is null
                || property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            var json = PlannedSettings.JsonName(property);
            var settingPath = prefix + json;
            entries.Add((settingPath, type, property));
            if (NestedType(property.PropertyType) is { } nested)
            {
                Walk(nested, settingPath + (property.PropertyType.IsGenericType ? "[]." : "."), path, entries);
            }
        }

        path.Remove(type);
    }

    private static IEnumerable<Assembly> LoadAssemblies()
    {
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "Autopilot.*.dll").Concat(Directory.EnumerateFiles(AppContext.BaseDirectory, "autopilot.dll")))
        {
            if (Path.GetFileName(file).Contains("Tests", StringComparison.Ordinal))
            {
                continue;
            }

            yield return Assembly.LoadFrom(file);
        }
    }

    private static IEnumerable<Type> TypesOf(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    /// <summary>The (module, metadata token) of every method a method body calls or takes the address of.</summary>
    private static IEnumerable<(Module, int)> CalledMethods(MethodBase method)
    {
        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or BadImageFormatException)
        {
            yield break;
        }

        if (il is null)
        {
            yield break;
        }

        var i = 0;
        while (i < il.Length)
        {
            short value = il[i++];
            if (value == 0xFE && i < il.Length)
            {
                value = (short)(0xFE00 | il[i++]);
            }

            if (!OpCodesByValue.TryGetValue(value, out var op))
            {
                yield break;
            }

            var size = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, i)),
                _ => 4,
            };

            if (op.OperandType == OperandType.InlineMethod && i + 4 <= il.Length
                && (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn || op == OpCodes.Newobj))
            {
                if (Resolve(method, BitConverter.ToInt32(il, i)) is { } callee)
                {
                    yield return (callee.Module, callee.MetadataToken);
                }
            }

            i += size;
        }
    }

    private static MethodBase? Resolve(MethodBase caller, int token)
    {
        try
        {
            return caller.Module.ResolveMethod(token, caller.DeclaringType?.IsGenericType == true ? caller.DeclaringType.GetGenericArguments() : null,
                caller.IsGenericMethod ? caller.GetGenericArguments() : null);
        }
        catch (Exception ex) when (ex is ArgumentException or BadImageFormatException or NotSupportedException)
        {
            return null;
        }
    }
}
