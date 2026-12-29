using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Autopilot.Core.Config;

/// <summary>Reads, checks and writes <c>.autopilot/autopilot.json</c>. The checks themselves live in the <c>*Validator</c> classes of this folder.</summary>
public static class ConfigLoader
{
    public static IReadOnlyList<string> KnownWorkItemTypes { get; } = ["local", "azure-devops"];
    public static IReadOnlyList<string> KnownPublisherTypes { get; } = ["local", "azure-devops", "github"];
    public static IReadOnlyList<string> KnownDiagnosticsTypes { get; } = ["none", "jsonl"];

    /// <summary>Module types that are known but not built yet.</summary>
    public static IReadOnlyList<string> NotAvailableYet { get; } = [];

    /// <summary>camelCase, comments and trailing commas allowed, enums as kebab-case strings.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = CreateOptions();

    public static string ConfigPath(string projectRoot, string? dataFolder = null) =>
        Path.Combine(dataFolder ?? Path.Combine(projectRoot, AutopilotConfig.FolderName), AutopilotConfig.FileName);

    public static bool Exists(string projectRoot, string? dataFolder = null) => File.Exists(ConfigPath(projectRoot, dataFolder));

    /// <summary>Loads the project's config. Throws <see cref="ConfigException"/> with a readable message.</summary>
    public static AutopilotConfig Load(string projectRoot, string? dataFolder = null) =>
        WithTrackedRemote(LoadFile(ConfigPath(projectRoot, dataFolder)), projectRoot);

    /// <summary>
    /// Reads the remote the base branch tracks from the repository at <paramref name="projectRoot"/>, unless the file or a
    /// module already names a remote (ADR 0145). The value is never written back.
    /// </summary>
    public static AutopilotConfig WithTrackedRemote(AutopilotConfig config, string projectRoot)
    {
        if (config.RemoteSetting is not null || config.TrackedRemote is not null
            || config.Modules.WorkItems.Settings.ContainsKey("remote") || config.Modules.Publisher.Settings.ContainsKey("remote"))
        {
            return config;
        }

        return Git.TrackedRemote.Read(projectRoot, config.BaseBranch) is { } tracked ? config with { TrackedRemote = tracked } : config;
    }

    public static AutopilotConfig LoadFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new ConfigException($"Config file not found: {path}. Run 'autopilot init' to create it.");
        }

        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>
    /// Parses the file onto the defaults: the JSON is deep-merged over the serialized
    /// <see cref="AutopilotConfig"/> defaults (objects merge key by key, arrays and values replace), so a
    /// file that sets only <c>roles.triage.model</c> keeps every other triage default.
    /// </summary>
    public static AutopilotConfig Parse(string json, string source = "autopilot.json")
    {
        try
        {
            var node = JsonNode.Parse(json, nodeOptions: null, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? throw new ConfigException($"{source} is empty.");
            if (node is not JsonObject user)
            {
                throw new ConfigException($"{source} must hold one JSON object ({{ ... }}).");
            }

            var merged = JsonSerializer.SerializeToNode(new AutopilotConfig(), JsonOptions)!.AsObject();
            // An unset stayHuman stays unset, so the mode can pick its default (ADR 0214).
            (merged["pool"]?["master"] as JsonObject)?.Remove("stayHuman");
            MergeInto(merged, user);
            var config = merged.Deserialize<AutopilotConfig>(JsonOptions)
                ?? throw new ConfigException($"{source} is empty.");
            if (user["sync"] is JsonObject { } sync && sync["writeBack"] is JsonObject)
            {
                // The defaults are merged under the file, so only here is it known that the project set sync.writeBack (ADR 0137).
                config = config with { Sync = config.Sync with { WriteBack = config.Sync.WriteBack with { Declared = true } } };
            }

            return ApplyGatePreset(config);
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" (line {line + 1})" : string.Empty;
            throw new ConfigException($"{source} is not valid JSON{where}: {ex.Message}");
        }
    }

    /// <summary>
    /// The preset step: a limit counts as the project's own setting only when the file sets it and it differs from
    /// what applies without it (the preset's value, or the built-in default). Anything else is dropped here, so the
    /// preset or the default is its source and a later change of gate.preset moves it.
    /// </summary>
    private static AutopilotConfig ApplyGatePreset(AutopilotConfig config) =>
        config.Gate is null ? config : config with { Gate = Autopilot.Core.Gate.GateLimitResolver.DropRedundant(config.Gate) };

    /// <summary>Copies <paramref name="overlay"/> onto <paramref name="target"/>: objects merge, everything else replaces. Keys match ignoring case.</summary>
    public static void MergeInto(JsonObject target, JsonObject overlay)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(overlay);
        foreach (var (key, value) in overlay.ToList())
        {
            var existingKey = target.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null && target[existingKey] is JsonObject targetChild && value is JsonObject overlayChild)
            {
                MergeInto(targetChild, overlayChild);
                continue;
            }

            if (existingKey is not null)
            {
                target.Remove(existingKey);
            }

            target[existingKey ?? key] = value?.DeepClone();
        }
    }

    public static string Serialize(AutopilotConfig config) => JsonSerializer.Serialize(config, JsonOptions);

    public static void Save(AutopilotConfig config, string projectRoot, string? dataFolder = null) => SaveFile(config, ConfigPath(projectRoot, dataFolder), projectRoot);

    /// <summary>
    /// Writes only what the person set (ADR 0150): a value equal to its built-in default is left out unless the file already holds
    /// that key, so <see cref="Parse"/> gives the same config as the full file would. <c>spec.uiPaths</c> never keeps an Autopilot-own
    /// folder in a project that is not Autopilot itself (<paramref name="projectRoot"/> null: not Autopilot).
    /// </summary>
    public static void SaveFile(AutopilotConfig config, string path, string? projectRoot = null)
    {
        if (!IsAutopilotRepository(projectRoot) && config.Spec?.UiPaths is { } ui && ui.Any(IsAutopilotOwnPath))
        {
            config = config with { Spec = config.Spec with { UiPaths = [.. ui.Where(p => !IsAutopilotOwnPath(p))] } };
        }

        var node = JsonSerializer.SerializeToNode(config, JsonOptions)!.AsObject();
        var defaults = JsonSerializer.SerializeToNode(new AutopilotConfig(), JsonOptions)!.AsObject();
        JsonObject? existing = null;
        try
        {
            if (File.Exists(path))
            {
                existing = JsonNode.Parse(File.ReadAllText(path), nodeOptions: null, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            }
        }
        catch (JsonException)
        {
            // An unreadable file holds no keys we must keep; it is replaced as before.
        }

        PruneDefaults(node, defaults, existing);
        Autopilot.Core.Workspace.WorkspaceHistory.WriteSettings(path, node.ToJsonString(JsonOptions) + Environment.NewLine);
    }

    /// <summary>Removes Autopilot-own folders from <c>spec.uiPaths</c> of a settings object unless the repository is Autopilot itself.</summary>
    public static void DropAutopilotUiPaths(JsonObject settings, string? projectRoot)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (IsAutopilotRepository(projectRoot)
            || Child(settings, "spec") is not JsonObject spec
            || Child(spec, "uiPaths") is not JsonArray paths)
        {
            return;
        }

        var key = spec.Select(p => p.Key).First(k => string.Equals(k, "uiPaths", StringComparison.OrdinalIgnoreCase));
        var kept = paths.Where(p => p is not JsonValue v || !v.TryGetValue<string>(out var s) || !IsAutopilotOwnPath(s)).Select(p => p?.DeepClone()).ToArray();
        if (kept.Length != paths.Count)
        {
            spec[key] = new JsonArray(kept);
        }
    }

    private static bool IsAutopilotRepository(string? projectRoot) =>
        projectRoot is not null && Directory.Exists(Path.Combine(projectRoot, "src", "Autopilot.Web"));

    private static bool IsAutopilotOwnPath(string pattern) =>
        pattern.Trim().Replace('\\', '/').StartsWith("src/Autopilot.", StringComparison.OrdinalIgnoreCase);

    private static JsonNode? Child(JsonObject? parent, string key)
    {
        if (parent is null)
        {
            return null;
        }

        var found = parent.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        return found is null ? null : parent[found];
    }

    private static bool Has(JsonObject? parent, string key) =>
        parent is not null && parent.Any(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    private static void PruneDefaults(JsonObject node, JsonObject defaults, JsonObject? existing)
    {
        foreach (var (key, value) in node.ToList())
        {
            if (Has(existing, key) || !Has(defaults, key))
            {
                // A key the file holds stays, and so does a key with no default; objects still lose their untouched members below.
                if (value is JsonObject kept && Child(defaults, key) is JsonObject keptDefaults && Has(existing, key) && Child(existing, key) is JsonObject keptExisting)
                {
                    PruneDefaults(kept, keptDefaults, keptExisting);
                }

                continue;
            }

            var def = Child(defaults, key);
            if (value is JsonObject obj && def is JsonObject defObj)
            {
                PruneDefaults(obj, defObj, null);
                if (obj.Count == 0)
                {
                    node.Remove(key);
                }
            }
            else if (JsonNode.DeepEquals(value, def))
            {
                node.Remove(key);
            }
        }
    }

    /// <summary>Returns every problem in plain English. An empty list means the config is usable.</summary>
    public static IReadOnlyList<string> Validate(AutopilotConfig config) => Validate(config, null, null);

    /// <summary>
    /// Like <see cref="Validate(AutopilotConfig)"/>, and with the workspace known also checks <c>related</c>: the project
    /// itself (<paramref name="ownKey"/>) and a key that is not in <paramref name="knownProjects"/> are refused.
    /// The order of the problems is the order of these calls.
    /// </summary>
    public static IReadOnlyList<string> Validate(AutopilotConfig config, string? ownKey, IReadOnlyCollection<string>? knownProjects)
    {
        var problems = new List<string>();
        ProjectBasicsValidator.Related(config, ownKey, knownProjects, problems);
        ProjectBasicsValidator.Git(config, problems);
        ProjectBasicsValidator.Policy(config, problems);
        KnowledgeValidator.Check(config, problems);
        ProjectBasicsValidator.Naming(config, problems);
        IntakeValidator.Webhook(config.Notifications?.Webhook, problems);
        IntakeValidator.Github(config.Intake?.Github, problems);
        IntakeValidator.PullRequestFeedback(config.PullRequests?.Feedback, problems);
        IntakeValidator.AzureDevOps(config.Intake?.AzureDevOps, problems);
        IntakeValidator.Http(config.Intake?.Http, problems);
        SyncValidator.OnChange(config.Sync?.OnChange, problems);
        SyncValidator.WriteBack(config.Sync?.WriteBack, problems);
        PoolValidator.Check(config, problems);
        ModelValidator.ModelSettings("", config.Model, config.Effort, problems);
        ModelValidator.Runner(config, problems);
        ModelValidator.ModelSettings("pool.", config.Pool?.Model, config.Pool?.Effort, problems);
        GateValidator.Check(config, problems);
        AgentRolesValidator.Roles(config, problems);
        AgentRolesValidator.Spec(config, problems);
        VerifyValidator.Check(config, problems);
        ReviewValidator.SecondOpinion(config, problems);
        ReviewValidator.Investigate(config, problems);
        McpValidator.Check(config, problems);
        EnvironmentValidator.Sandbox(config, problems);
        EnvironmentValidator.PassEnvironment(config, problems);
        EnvironmentValidator.Modules(config, problems);
        return problems;
    }

    /// <summary>
    /// True when a glob pattern names something under <c>.autopilot/</c> explicitly. Broad patterns such
    /// as <c>**</c> are allowed: <c>.autopilot/**</c> is always protected by the hook and the gate.
    /// </summary>
    public static bool TargetsAutopilotFolder(string pattern)
    {
        var normalized = pattern.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.TrimStart('/');
        return normalized.Equals(AutopilotConfig.FolderName, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(AutopilotConfig.FolderName + "/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("**/" + AutopilotConfig.FolderName, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".autopilot*", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".*", StringComparison.Ordinal);
    }

    /// <summary>Why an icon path of the <c>mcp</c> setting is refused (ADR 0283), or null. A path relative to the config folder, inside it, of an image type.</summary>
    public static string? McpIconProblem(string icon) => McpValidator.IconProblem(icon);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,

            // Readable files: quotes and plus signs are written as they are, not as unicode escapes.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>The config file is missing or cannot be read. The message says what to do.</summary>
public sealed class ConfigException(string message) : Exception(message);
