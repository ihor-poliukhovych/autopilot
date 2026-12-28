using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Autopilot.Core.Process;

namespace Autopilot.Core.Config;

/// <summary>Reads, checks and writes <c>.autopilot/autopilot.json</c>.</summary>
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

    private static void ValidateAdrPath(string? path, List<string> problems)
    {
        var slashed = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (slashed.Length == 0 || Path.IsPathRooted(slashed) || slashed.StartsWith('/') || slashed.Contains(':')
            || slashed.Split('/').Any(part => part is ".." or "."))
        {
            problems.Add($"adr.path is \"{path}\". Use a folder inside the project, for example \"docs/adr\".");
        }
    }

    /// <summary>Returns every problem in plain English. An empty list means the config is usable.</summary>
    public static IReadOnlyList<string> Validate(AutopilotConfig config) => Validate(config, null, null);

    /// <summary>
    /// Like <see cref="Validate(AutopilotConfig)"/>, and with the workspace known also checks <c>related</c>: the project
    /// itself (<paramref name="ownKey"/>) and a key that is not in <paramref name="knownProjects"/> are refused.
    /// </summary>
    public static IReadOnlyList<string> Validate(AutopilotConfig config, string? ownKey, IReadOnlyCollection<string>? knownProjects)
    {
        var problems = new List<string>();
        ValidateRelated(config, ownKey, knownProjects, problems);

        if (config.RemoteSetting is not null && string.IsNullOrWhiteSpace(config.RemoteSetting) || config.Remote.StartsWith('-'))
        {
            problems.Add("remote must be the name of a git remote, for example \"origin\".");
        }

        if (string.IsNullOrWhiteSpace(config.BaseBranch))
        {
            problems.Add("baseBranch is empty. Set it to the branch agent work starts from, for example \"main\".");
        }

        if (string.IsNullOrWhiteSpace(config.BranchPrefix))
        {
            problems.Add("branchPrefix is empty. Use something like \"autopilot/\" so agent branches are easy to spot.");
        }

        if (config.Commands is null)
        {
            problems.Add("commands is missing. Add \"commands\": { \"build\": \"...\", \"test\": \"...\" }.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(config.Commands.Build))
            {
                problems.Add("commands.build is empty. Set the command that builds the project, for example \"dotnet build\".");
            }

            if (string.IsNullOrWhiteSpace(config.Commands.Test))
            {
                problems.Add("commands.test is empty. Set the command that runs the tests, for example \"dotnet test\".");
            }
        }

        var writable = config.WritablePaths?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
        if (writable.Count == 0)
        {
            problems.Add("writablePaths is empty. Fill in the folders the agent may change, as glob patterns relative to the project root, for example \"src/MyApp/**\" and \"tests/MyApp.Tests/**\". Keep it to source and test folders.");
        }

        foreach (var pattern in writable.Where(TargetsAutopilotFolder))
        {
            problems.Add($"writablePaths entry \"{pattern}\" points into .autopilot/. The agent may never change its own settings; remove it.");
        }

        foreach (var problem in (config.Context ?? []).Select(ContextPaths.Problem).OfType<string>())
        {
            problems.Add(problem);
        }

        if (!string.Equals(config.Merge?.By, MergeConfig.Human, StringComparison.Ordinal))
        {
            problems.Add($"merge.by is \"{config.Merge?.By}\". The only value is \"{MergeConfig.Human}\": a person always merges.");
        }

        if (config.AutoQueue is null)
        {
            problems.Add("autoQueue is missing. Remove the \"autoQueue\" key to use the defaults, or fill in enabled and maxRisk.");
        }

        if (config.Identity is { } identity)
        {
            if (string.IsNullOrWhiteSpace(identity.Name) || identity.Name.Length > 100 || identity.Name.Any(char.IsControl))
            {
                problems.Add("identity.name must be a short name such as \"Autopilot\".");
            }

            if (string.IsNullOrWhiteSpace(identity.Email) || identity.Email.Length > 200 || identity.Email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !identity.Email.Contains('@', StringComparison.Ordinal))
            {
                problems.Add("identity.email must be an address such as \"autopilot@localhost\", with no spaces.");
            }
        }

        if (!TrustLevels.All.Contains(config.Trust ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"trust is \"{config.Trust}\". Use one of: {string.Join(", ", TrustLevels.All)}.");
        }

        if (!Config.RepoAssets.All.Contains(config.RepoAssets ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"repoAssets is \"{config.RepoAssets}\". Use one of: {string.Join(", ", Config.RepoAssets.All)}.");
        }

        if ((config.RepoAssetFiles?.Count ?? 0) > Config.RepoAssets.MaxFiles)
        {
            problems.Add($"repoAssetFiles lists {config.RepoAssetFiles!.Count} files. Select at most {Config.RepoAssets.MaxFiles}.");
        }

        foreach (var file in config.RepoAssetFiles ?? [])
        {
            if (!Config.RepoAssets.IsValidFilePath(file))
            {
                problems.Add($"repoAssetFiles has \"{file}\". Use a path inside the repository, such as \".claude/rules/code-style.md\".");
            }
        }

        if (!KbStorage.All.Contains(config.Kb?.Storage ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"kb.storage is \"{config.Kb?.Storage}\". Use one of: {string.Join(", ", KbStorage.All)}.");
        }

        if (Knowledge.FolderKnowledge.Problem(config.Kb?.Folder) is { } folderProblem)
        {
            problems.Add($"kb.folder: {folderProblem}");
        }

        if (!CommitStyles.All.Contains(config.CommitStyle ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"commitStyle is \"{config.CommitStyle}\". Use one of: {string.Join(", ", CommitStyles.All)}.");
        }

        if (Autopilot.Core.Pipeline.PipelineRegistry.Find(config.Pipeline) is null)
        {
            problems.Add($"pipeline is \"{config.Pipeline}\". Use one of: {string.Join(", ", Autopilot.Core.Pipeline.PipelineRegistry.Ids)}, or remove it to use \"{Autopilot.Core.Pipeline.PipelineRegistry.DefaultId}\".");
        }

        problems.AddRange(Autopilot.Core.Git.NamingTemplates.Validate("branchTemplate", config.BranchTemplate, requireId: true));
        problems.AddRange(Autopilot.Core.Git.NamingTemplates.Validate("commitTemplate", config.CommitTemplate, requireId: false));
        problems.AddRange(Autopilot.Core.Git.NamingTemplates.Validate("prTitleTemplate", config.PrTitleTemplate, requireId: false));

        if (config.TargetBranchTemplate is not null
            && (string.IsNullOrWhiteSpace(config.TargetBranchTemplate)
                || !Autopilot.Core.Git.TargetBranchResolver.HasWildcardOrPlaceholder(config.TargetBranchTemplate)))
        {
            problems.Add($"targetBranchTemplate is \"{config.TargetBranchTemplate}\". It needs a wildcard (*) or a placeholder such as {{major}} or {{minor}}, for example \"release/release-{{major}}.{{minor}}.*\". Remove it to take no target from the task.");
        }

        problems.AddRange(ReleaseCatalog.Validate(config.Releases));
        ValidateAdrPath(config.Adr?.Path, problems);
        ValidateWebhook(config.Notifications?.Webhook, problems);
        ValidateIntake(config.Intake?.Github, problems);
        ValidatePullRequestFeedback(config.PullRequests?.Feedback, problems);
        ValidateAdoIntake(config.Intake?.AzureDevOps, problems);
        ValidateHttpIntake(config.Intake?.Http, problems);
        ValidateSync(config.Sync?.OnChange, problems);
        ValidateWriteBack(config.Sync?.WriteBack, problems);
        ValidatePool(config, problems);
        ValidateModelSettings("", config.Model, config.Effort, problems);
        if (!RunnerKinds.IsValid(config.Runner))
        {
            problems.Add($"runner is \"{config.Runner}\". Use one of: {string.Join(", ", RunnerKinds.All)}, or remove it.");
        }

        if (config.ApiKeyVariable is not null && !RunnerKinds.IsValidVariableName(config.ApiKeyVariable.Trim()))
        {
            problems.Add("apiKeyVariable must be the name of an environment variable (letters, digits and underscores), never the key itself. Remove it to use ANTHROPIC_API_KEY.");
        }
        ValidateModelSettings("pool.", config.Pool?.Model, config.Pool?.Effort, problems);

        if (config.Gate is null)
        {
            problems.Add("gate is missing. Remove the \"gate\" key to use the defaults, or fill in its limits.");
        }
        else
        {
            AddIfNotPositive(problems, "gate.maxFilesChanged", config.Gate.MaxFilesChanged);
            AddIfNotPositive(problems, "gate.maxSourceLinesChanged", config.Gate.MaxSourceLinesChanged);
            AddIfNotPositive(problems, "gate.maxSliceMultiplier", config.Gate.MaxSliceMultiplier);
            foreach (var (name, preset) in config.Gate.Presets ?? new Dictionary<string, GatePreset>())
            {
                if (preset is null)
                {
                    problems.Add($"gate.presets.{name} is empty. Give it maxFilesChanged and maxSourceLinesChanged.");
                    continue;
                }

                AddIfNotPositive(problems, $"gate.presets.{name}.maxFilesChanged", preset.MaxFilesChanged);
                AddIfNotPositive(problems, $"gate.presets.{name}.maxSourceLinesChanged", preset.MaxSourceLinesChanged);
            }

            if (!string.IsNullOrWhiteSpace(config.Gate.Preset) && GatePreset.Find(config.Gate, config.Gate.Preset) is null)
            {
                var names = string.Join(", ", (config.Gate.Presets ?? new Dictionary<string, GatePreset>()).Keys);
                problems.Add($"gate.preset is \"{config.Gate.Preset}\". Use one of: {names}, or remove it.");
            }

            if ((config.Gate.DocPaths ?? []).Any(string.IsNullOrWhiteSpace))
            {
                problems.Add("gate.docPaths has an empty entry. Remove it, or list glob patterns such as \"docs/**\".");
            }

            if ((config.Gate.GeneratedPaths ?? []).Any(string.IsNullOrWhiteSpace))
            {
                problems.Add("gate.generatedPaths has an empty entry. Remove it, or list glob patterns such as \"**/Migrations/*.Designer.cs\".");
            }

            if ((config.Gate.AlwaysRunTests ?? []).Any(e => e is null || string.IsNullOrWhiteSpace(e.Project)))
            {
                problems.Add("gate.alwaysRunTests has an entry without a project. Give each entry a test project path, for example \"tests/Foo.Tests/Foo.Tests.csproj\".");
            }

            if (config.Gate.CommandTimeoutMinutes is { } gateMinutes &&gateMinutes is <= 0 or > 24 * 60)
            {
                problems.Add($"gate.commandTimeoutMinutes is {gateMinutes}. It must be between 1 and {24 * 60} (minutes). Remove it to use the default of {GateConfig.DefaultCommandTimeoutMinutes}.");
            }

            if (config.Gate.MaxConcurrentTestSteps < 1)
            {
                problems.Add($"gate.maxConcurrentTestSteps is {config.Gate.MaxConcurrentTestSteps}. It must be 1 or more. Remove it to use the default of 1.");
            }

            if (!GateScopes.All.Contains(config.Gate.Scope ?? string.Empty, StringComparer.Ordinal))
            {
                problems.Add($"gate.scope is \"{config.Gate.Scope}\". Use one of: {string.Join(", ", GateScopes.All)}.");
            }

            if (config.Gate.TestReport is null)
            {
                problems.Add("gate.testReport is missing. Remove the key to auto-detect the report format.");
            }
            else if (!TestReportKinds.All.Contains(config.Gate.TestReport.Kind ?? string.Empty, StringComparer.Ordinal))
            {
                problems.Add($"gate.testReport.kind is \"{config.Gate.TestReport.Kind}\". Use one of: {string.Join(", ", TestReportKinds.All)}.");
            }
        }

        if (config.Roles is null)
        {
            problems.Add("roles is missing. Remove the \"roles\" key to use the defaults.");
        }
        else
        {
            foreach (var role in Enum.GetValues<AgentRole>())
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(role.ToString());
                var roleConfig = config.Roles.For(role);
                if (roleConfig is null)
                {
                    problems.Add($"roles.{name} is missing. Remove it to use the default, or fill it in.");
                    continue;
                }

                AddIfNotPositive(problems, $"roles.{name}.maxToolCalls", roleConfig.MaxToolCalls);
                AddIfNotPositive(problems, $"roles.{name}.stallCalls", roleConfig.StallCalls);
                if (roleConfig.TimeoutMinutes is { } minutes && minutes is <= 0 or > 24 * 60)
                {
                    problems.Add($"roles.{name}.timeoutMinutes is {minutes}. It must be between 1 and {24 * 60} (minutes). Remove it to use the default of {RoleConfig.DefaultTimeoutMinutes(role)}.");
                }
                if (roleConfig.Runner is not null && !RunnerKinds.IsValid(roleConfig.Runner))
                {
                    problems.Add($"roles.{name}.runner is \"{roleConfig.Runner}\". Use one of: {string.Join(", ", RunnerKinds.All)}, or remove it.");
                }
                if (roleConfig.AllowedTools is null || roleConfig.AllowedTools.Count == 0)
                {
                    problems.Add($"roles.{name}.allowedTools is empty. The {name} agent needs at least Read, Grep and Glob.");
                }
            }
        }

        if (config.Spec is null)
        {
            problems.Add("spec is missing. Remove the \"spec\" key to use the defaults.");
        }
        else if (config.Spec.UiPaths is null || config.Spec.UiWords is null)
        {
            problems.Add("spec.uiPaths and spec.uiWords must be lists. Remove them to use the defaults, or use [] for none.");
        }

        if (config.Verify is null)
        {
            problems.Add("verify is missing. Remove the \"verify\" key to verify no environment.");
        }
        else if (config.Verify.Environments is null)
        {
            problems.Add("verify.environments must be a list. Use [\"dev\"], [\"dev\", \"prod\"] or [] for none.");
        }
        else
        {
            foreach (var environment in config.Verify.Environments.Where(e => !string.Equals(e?.Trim(), VerifyConfig.Dev, StringComparison.OrdinalIgnoreCase) && !string.Equals(e?.Trim(), VerifyConfig.Prod, StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"verify.environments has \"{environment}\". Use \"dev\" or \"prod\".");
            }

            foreach (var (environment, command) in config.Verify.DeployedCommitCommand ?? new Dictionary<string, IReadOnlyList<string>>())
            {
                if (!string.Equals(environment?.Trim(), VerifyConfig.Dev, StringComparison.OrdinalIgnoreCase) && !string.Equals(environment?.Trim(), VerifyConfig.Prod, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"verify.deployedCommitCommand has the key \"{environment}\". Use \"dev\" or \"prod\".");
                }
                else if (command is null || command.Count == 0 || command.Any(string.IsNullOrWhiteSpace))
                {
                    problems.Add($"verify.deployedCommitCommand.{environment} must be a list of arguments, for example [\"scripts/deployed-commit.sh\"].");
                }
            }
        }

        foreach (var (environment, command) in config.Verify?.CheckCommand ?? new Dictionary<string, VerifyCheckCommand>())
        {
            if (!string.Equals(environment?.Trim(), VerifyConfig.Dev, StringComparison.OrdinalIgnoreCase) && !string.Equals(environment?.Trim(), VerifyConfig.Prod, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"verify.checkCommand has \"{environment}\". Use \"dev\" or \"prod\".");
            }
            else if (command is null || command.Args is null || command.Args.Count == 0 || string.IsNullOrWhiteSpace(command.Args[0]))
            {
                problems.Add($"verify.checkCommand.{environment} needs \"args\": the executable and its arguments as a list.");
            }
            else if (command.TimeoutSeconds is <= 0 or > 24 * 3600)
            {
                problems.Add($"verify.checkCommand.{environment}.timeoutSeconds is {command.TimeoutSeconds}. It must be between 1 and {24 * 3600}.");
            }
        }

        ValidateSecondOpinion(config, problems);
        ValidateInvestigate(config, problems);
        ValidateMcp(config, problems);

        if (config.Sandbox?.RunAs is { } runAs && string.IsNullOrWhiteSpace(runAs))
        {
            problems.Add("sandbox.runAs is empty. Name a Windows account such as \"agent\", or remove the key to run as the current user.");
        }

        foreach (var name in config.PassEnvironment ?? [])
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add("passEnvironment has an empty entry. Remove it.");
            }
            else if (ChildEnvironment.IsNeverPassed(name))
            {
                problems.Add($"passEnvironment entry \"{name}\" is not allowed: ANTHROPIC_* and AUTOPILOT_* variables are never passed to the agent or to build and test commands. Remove it.");
            }
            else if (config.ApiKeyVariable is { } keyVariable && string.Equals(name.Trim(), keyVariable.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"passEnvironment entry \"{name}\" is the apiKeyVariable: the key reaches only the claude process of an api runner, never build and test commands. Remove it.");
            }
        }

        if (config.Modules is null)
        {
            problems.Add("modules is missing. Remove the \"modules\" key to use local files.");
        }
        else
        {
            CheckModule(problems, "modules.workItems", config.Modules.WorkItems, KnownWorkItemTypes);
            CheckModule(problems, "modules.publisher", config.Modules.Publisher, KnownPublisherTypes);
            CheckModule(problems, "modules.diagnostics", config.Modules.Diagnostics, KnownDiagnosticsTypes);
        }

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

    private static void ValidateRelated(AutopilotConfig config, string? ownKey, IReadOnlyCollection<string>? knownProjects, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var related in config.Related ?? [])
        {
            var key = related?.Project?.Trim() ?? string.Empty;
            if (key.Length == 0)
            {
                problems.Add("related has an entry without a \"project\". Name a project of this workspace, for example { \"project\": \"backend\", \"why\": \"its API contracts\" }.");
            }
            else if (ownKey is not null && string.Equals(key, ownKey, StringComparison.Ordinal))
            {
                problems.Add($"related names the project itself (\"{key}\"). Name another project.");
            }
            else if (!seen.Add(key))
            {
                problems.Add($"related names \"{key}\" more than once. Keep one entry per project.");
            }
            else if (knownProjects is not null && !knownProjects.Contains(key, StringComparer.Ordinal))
            {
                problems.Add($"related names \"{key}\", which is not a project of this workspace. Run 'autopilot project list' for the keys.");
            }
        }
    }

    private static void ValidateInvestigate(AutopilotConfig config, List<string> problems)
    {
        var investigate = config.Investigate;
        if (investigate is null)
        {
            problems.Add("investigate is missing. Remove the \"investigate\" key to use the defaults.");
            return;
        }

        AddIfNotPositive(problems, "investigate.timeoutMinutes", investigate.TimeoutMinutes);
        AddIfNotPositive(problems, "investigate.maxToolCalls", investigate.MaxToolCalls);
        if (investigate.MaxCostUsd is <= 0)
        {
            problems.Add("investigate.maxCostUsd must be above 0. Remove it for no cap.");
        }

        foreach (var (server, tools) in investigate.Mcp ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            if (string.IsNullOrWhiteSpace(server) || server.Contains("__", StringComparison.Ordinal))
            {
                problems.Add($"investigate.mcp has the server name \"{server}\". Use a name of the project's .mcp.json without \"__\".");
            }

            if (tools is null || tools.Count == 0)
            {
                problems.Add($"investigate.mcp.{server} lists no tool. Name each tool the investigation may call, or remove the server.");
            }
            else if (tools.Any(t => string.IsNullOrWhiteSpace(t) || t.Contains('*', StringComparison.Ordinal) || t.Contains("__", StringComparison.Ordinal)))
            {
                problems.Add($"investigate.mcp.{server} has a tool that is empty, has a wildcard or has \"__\". Name each tool exactly, as the server calls it.");
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex McpNamePattern = new("^[A-Za-z0-9_.-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The <c>mcp</c> setting (ADR 0174): names only, no wildcard, the same rules as <c>investigate.mcp</c>.</summary>
    private static void ValidateMcp(AutopilotConfig config, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in config.Mcp ?? [])
        {
            var server = entry?.Server ?? string.Empty;
            if (!McpNamePattern.IsMatch(server) || server.Contains("__", StringComparison.Ordinal))
            {
                problems.Add($"mcp has the server name \"{server}\". Use a name of the project's .mcp.json with letters, digits, \"-\", \".\" or a single \"_\", and no \"__\".");
                continue;
            }

            if (!seen.Add(server))
            {
                problems.Add($"mcp lists the server \"{server}\" twice. Keep one entry.");
            }

            if (entry!.Icon is not null && McpIconProblem(entry.Icon) is { } iconProblem)
            {
                problems.Add($"mcp.{server}.icon \"{entry.Icon}\" {iconProblem}");
            }

            foreach (var (step, tools) in entry!.Tools ?? new Dictionary<string, IReadOnlyList<string>>())
            {
                if (!McpServerAccess.Steps.Contains(step, StringComparer.Ordinal))
                {
                    problems.Add($"mcp.{server} has the step \"{step}\". Use one of: {string.Join(", ", McpServerAccess.Steps)}.");
                    continue;
                }

                foreach (var tool in tools ?? [])
                {
                    if (string.IsNullOrWhiteSpace(tool) || !McpNamePattern.IsMatch(tool) || tool.Contains("__", StringComparison.Ordinal))
                    {
                        problems.Add($"mcp.{server}.{step} has the tool \"{tool}\", which is empty, has a wildcard or other characters outside the allowed pattern, or has \"__\". Name each tool exactly, as the server calls it.");
                    }
                }
            }
        }
    }

    /// <summary>Why an icon path of the <c>mcp</c> setting is refused (ADR 0283), or null. A path relative to the config folder, inside it, of an image type.</summary>
    public static string? McpIconProblem(string icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return "is empty. Name an image file in the config folder, or remove the icon.";
        }

        if (Path.IsPathRooted(icon) || icon.StartsWith('/') || icon.StartsWith('\\')
            || (icon.Length >= 2 && char.IsAsciiLetter(icon[0]) && icon[1] == ':'))
        {
            return "is absolute. Use a path relative to the project's config folder.";
        }

        var depth = 0;
        foreach (var part in icon.Split('/', '\\'))
        {
            if (part == "..")
            {
                depth--;
            }
            else if (part is not ("." or ""))
            {
                depth++;
            }

            if (depth < 0)
            {
                return "leaves the project's config folder. Keep the file inside it.";
            }
        }

        return McpServerAccess.IconExtensions.Contains(Path.GetExtension(icon), StringComparer.OrdinalIgnoreCase)
            ? null
            : $"is not an image type. Use one of: {string.Join(", ", McpServerAccess.IconExtensions)}.";
    }

    private static void ValidateSecondOpinion(AutopilotConfig config, List<string> problems)
    {
        var second = config.SecondOpinion;
        if (second is null)
        {
            problems.Add("secondOpinion is missing. Remove the \"secondOpinion\" key to use the defaults.");
            return;
        }

        if (!second.Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(second.Model))
        {
            problems.Add("secondOpinion.model is empty. Name the model of the second opinion, or set secondOpinion.enabled to false.");
            return;
        }

        ValidateModelSettings("secondOpinion.", second.Model, null, problems);
        var same = new[] { config.Roles?.Reviewer?.Model, config.Model }
            .Any(m => !string.IsNullOrWhiteSpace(m) && string.Equals(m.Trim(), second.Model.Trim(), StringComparison.OrdinalIgnoreCase));
        if (same)
        {
            problems.Add($"secondOpinion.model is \"{second.Model}\", the same as the reviewer's model. A second opinion must use a different model.");
        }
    }

    private static void ValidateModelSettings(string prefix, string? model, string? effort, List<string> problems)
    {
        var known = Autopilot.Core.Models.KnownModels.Default;
        if (model is not null && !known.IsKnown(model))
        {
            problems.Add($"{prefix}model is \"{model}\". Use one of: {string.Join(", ", known.Ids)}, or remove it.");
        }

        if (effort is not null && !Autopilot.Core.Models.EffortLevels.IsValid(effort))
        {
            problems.Add($"{prefix}effort is \"{effort}\". Use one of: {string.Join(", ", Autopilot.Core.Models.EffortLevels.All)}, or remove it.");
        }
    }

    private static void ValidateSync(SyncOnChangeConfig? onChange, List<string> problems)
    {
        if (onChange is null)
        {
            return;
        }

        var hasCommand = !string.IsNullOrWhiteSpace(onChange.Command);
        var events = onChange.Events ?? [];
        foreach (var name in events)
        {
            if (!SyncEvents.All.Contains(name ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.onChange.events has \"{name}\". Use only: {string.Join(", ", SyncEvents.All)}.");
            }
        }

        if (hasCommand && events.Count == 0)
        {
            problems.Add("sync.onChange.command is set but sync.onChange.events is empty. List the events that run it, or remove the command.");
        }
        else if (!hasCommand && events.Count > 0)
        {
            problems.Add("sync.onChange.events is set but sync.onChange.command is empty. Set the command, or remove the events.");
        }
    }

    private static void ValidateWriteBack(SyncWriteBackConfig? writeBack, List<string> problems)
    {
        if (writeBack is null)
        {
            return;
        }

        if (!WriteBackModes.All.Contains(writeBack.Mode ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.mode is \"{writeBack.Mode}\". Use one of: {string.Join(", ", WriteBackModes.All)}.");
        }

        if (writeBack.States is { } states)
        {
            if (!string.IsNullOrWhiteSpace(states.DoneOn) && !WriteBackStates.DoneOnEvents.Contains(states.DoneOn.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.writeBack.states.doneOn is \"{states.DoneOn}\". Use one of: {string.Join(", ", WriteBackStates.DoneOnEvents)}.");
            }

            if (!string.IsNullOrWhiteSpace(states.DoneOn) && string.IsNullOrWhiteSpace(states.Done))
            {
                problems.Add("sync.writeBack.states.doneOn is set but states.done is not. Set the done state, or remove doneOn.");
            }
        }

        if (writeBack.FinalComment is { } final)
        {
            if (!WriteBackModes.All.Contains(final.Mode ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.writeBack.finalComment.mode is \"{final.Mode}\". Use one of: {string.Join(", ", WriteBackModes.All)}.");
            }

            if (!FinalCommentLanguages.All.Contains(final.Language ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.writeBack.finalComment.language is \"{final.Language}\". Use one of: {string.Join(", ", FinalCommentLanguages.All)}.");
            }

            if (!FinalCommentSignatures.All.Contains(final.Signature ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.writeBack.finalComment.signature is \"{final.Signature}\". Use one of: {string.Join(", ", FinalCommentSignatures.All)}.");
            }
        }

        if (writeBack.Language is { } language && !WriteBackLanguages.All.Contains(language.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.language is \"{language}\". Use one of: {string.Join(", ", WriteBackLanguages.All)}.");
        }

        if (writeBack.OnlyVerdict is { } onlyVerdict && !WriteBackVerdicts.All.Contains(onlyVerdict.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.onlyVerdict is \"{onlyVerdict}\". Use one of: {string.Join(", ", WriteBackVerdicts.All)}.");
        }

        if (writeBack.Signature is { } signature && (signature.Contains('\n', StringComparison.Ordinal) || signature.Contains('\r', StringComparison.Ordinal) || signature.Length > 200))
        {
            problems.Add("sync.writeBack.signature must be \"none\" or one line of at most 200 characters.");
        }

        foreach (var (name, rule) in writeBack.Events ?? new Dictionary<string, WriteBackRule>())
        {
            if (!SyncEvents.WriteBack.Contains(name ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.writeBack.events has \"{name}\". Use only: {string.Join(", ", SyncEvents.WriteBack)}.");
                continue;
            }

            if (string.Equals(name, SyncEvents.Triaged, StringComparison.OrdinalIgnoreCase) && rule is not null && rule.IsEmpty)
            {
                continue; // An empty triaged rule writes the built-in comment (ADR 0137).
            }

            if (rule is null || rule.IsEmpty)
            {
                problems.Add($"sync.writeBack.events.{name} writes nothing. Set comment, tag, state or close, or remove the event.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(rule.Close) && !WriteBackCloseReasons.All.Contains(rule.Close.Trim(), StringComparer.Ordinal))
            {
                problems.Add($"sync.writeBack.events.{name}.close is \"{rule.Close}\". Use one of: {string.Join(", ", WriteBackCloseReasons.All)}.");
            }

            if (!string.IsNullOrWhiteSpace(rule.Source) && rule.Source.Trim() is not ("github" or "azure-devops"))
            {
                problems.Add($"sync.writeBack.events.{name}.source is \"{rule.Source}\". Use github or azure-devops, or leave it out.");
            }

            if (!string.IsNullOrWhiteSpace(rule.Close) && string.Equals(rule.Source?.Trim(), "azure-devops", StringComparison.Ordinal))
            {
                problems.Add($"sync.writeBack.events.{name}.close cannot be used for azure-devops, which has no generic close. Set state to the tracker's own state name.");
            }

            foreach (var unknown in Autopilot.Core.Sync.WriteBackTemplate.UnknownPlaceholders(rule.Comment))
            {
                problems.Add($"sync.writeBack.events.{name}.comment uses {{{unknown}}}. The placeholders are: {string.Join(", ", WriteBackPlaceholders.All.Select(p => "{" + p + "}"))}.");
            }

            if (rule.Tag is { } tag && (tag.Contains(';', StringComparison.Ordinal) || tag.Contains(',', StringComparison.Ordinal)))
            {
                problems.Add($"sync.writeBack.events.{name}.tag must be one tag without ';' or ','; got \"{tag}\".");
            }
        }
    }

    private static void ValidateAdoIntake(AzureDevOpsIntakeConfig? ado, List<string> problems)
    {
        if (ado is null)
        {
            return;
        }

        if (ado.AutoQueue is not null && !IntakeAutoQueue.IsValid(ado.AutoQueue))
        {
            problems.Add($"intake.azureDevOps.autoQueue must be one of {string.Join(", ", IntakeAutoQueue.All)}; got \"{ado.AutoQueue}\".");
        }

        if (ado.IntervalMinutes is < GithubIntakeConfig.MinIntervalMinutes or > GithubIntakeConfig.MaxIntervalMinutes)
        {
            problems.Add($"intake.azureDevOps.intervalMinutes must be between {GithubIntakeConfig.MinIntervalMinutes} and {GithubIntakeConfig.MaxIntervalMinutes}.");
        }
    }

    private static void ValidateHttpIntake(HttpIntakeConfig? http, List<string> problems)
    {
        if (http is null)
        {
            return;
        }

        if (http.Url is not null && !HttpIntakeConfig.IsUrl(http.Url))
        {
            problems.Add("intake.http.url must be an https address (http only for this machine itself) without a user name or password.");
        }

        if (http.TokenEnvVar is not null && !HttpIntakeConfig.IsTokenEnvVar(http.TokenEnvVar))
        {
            problems.Add($"intake.http.tokenEnvVar must be the name of an environment variable that starts with {HttpIntakeConfig.TokenEnvVarPrefix}, never the token itself.");
        }

        if (http.Enabled)
        {
            foreach (var (key, value) in new[] { ("url", http.Url), ("project", http.Project), ("tokenEnvVar", http.TokenEnvVar), ("runner", http.Runner) })
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    problems.Add($"intake.http.{key} is required when intake.http.enabled is true.");
                }
            }
        }

        if (http.AutoQueue is not null && !IntakeAutoQueue.IsValid(http.AutoQueue))
        {
            problems.Add($"intake.http.autoQueue must be one of {string.Join(", ", IntakeAutoQueue.All)}; got \"{http.AutoQueue}\".");
        }

        if (http.IntervalSeconds is < HttpIntakeConfig.MinIntervalSeconds or > HttpIntakeConfig.MaxIntervalSeconds)
        {
            problems.Add($"intake.http.intervalSeconds must be between {HttpIntakeConfig.MinIntervalSeconds} and {HttpIntakeConfig.MaxIntervalSeconds}.");
        }

        if (http.LeaseSeconds is < HttpIntakeConfig.MinLeaseSeconds or > HttpIntakeConfig.MaxLeaseSeconds)
        {
            problems.Add($"intake.http.leaseSeconds must be between {HttpIntakeConfig.MinLeaseSeconds} and {HttpIntakeConfig.MaxLeaseSeconds}.");
        }
    }

    private static void ValidatePullRequestFeedback(PullRequestFeedbackConfig? feedback, List<string> problems)
    {
        if (feedback is null)
        {
            return;
        }

        foreach (var author in feedback.AllowedAuthors ?? [])
        {
            if (!PullRequestFeedbackConfig.IsLogin(author))
            {
                problems.Add($"pullRequests.feedback.allowedAuthors entry \"{author}\" is not a GitHub login.");
            }
        }

        if (feedback.MaxRounds is < 1 or > PullRequestFeedbackConfig.MaxRoundsCeiling)
        {
            problems.Add($"pullRequests.feedback.maxRounds must be between 1 and {PullRequestFeedbackConfig.MaxRoundsCeiling}.");
        }
    }

    private static void ValidateIntake(GithubIntakeConfig? github, List<string> problems)
    {
        if (github is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(github.Repository) && !GithubIntakeConfig.IsRepository(github.Repository))
        {
            problems.Add("intake.github.repository must look like owner/name, for example \"acme/widgets\".");
        }

        if (github.Enabled && string.IsNullOrWhiteSpace(github.Repository))
        {
            problems.Add("intake.github is on but intake.github.repository is empty. Set it to owner/name or switch the intake off.");
        }

        foreach (var label in github.Labels ?? [])
        {
            if (!GithubIntakeConfig.IsLabel(label))
            {
                problems.Add($"intake.github.labels entry \"{label}\" is not a plain label name.");
            }
        }

        if (github.Enabled && (github.Labels is null || github.Labels.Count == 0))
        {
            problems.Add("intake.github.labels is empty. List at least one label (for example bug).");
        }

        if (github.AutoQueue is not null && !IntakeAutoQueue.IsValid(github.AutoQueue))
        {
            problems.Add($"intake.github.autoQueue must be one of {string.Join(", ", IntakeAutoQueue.All)}; got \"{github.AutoQueue}\".");
        }

        if (github.IntervalMinutes is < GithubIntakeConfig.MinIntervalMinutes or > GithubIntakeConfig.MaxIntervalMinutes)
        {
            problems.Add($"intake.github.intervalMinutes must be between {GithubIntakeConfig.MinIntervalMinutes} and {GithubIntakeConfig.MaxIntervalMinutes}.");
        }
    }

    private static void ValidateWebhook(WebhookConfig? webhook, List<string> problems)
    {
        if (webhook is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(webhook.Url)
            && !(Uri.TryCreate(webhook.Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            problems.Add("notifications.webhook.url must be a full http or https address, or left out to turn notifications off.");
        }

        foreach (var name in webhook.Events ?? [])
        {
            if (!WebhookEvents.All.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"notifications.webhook.events entry \"{name}\" is unknown. Use any of: {string.Join(", ", WebhookEvents.All)}.");
            }
        }
    }

    private static void ValidatePool(AutopilotConfig config, List<string> problems)
    {
        if (config.Pool is not { } pool)
        {
            problems.Add("pool is missing. Remove the \"pool\" key to use the defaults.");
            return;
        }

        if (pool.Concurrency is < 1 or > PoolConfig.MaxConcurrency)
        {
            problems.Add($"pool.concurrency is {pool.Concurrency}. Use a number from 1 to {PoolConfig.MaxConcurrency}.");
        }

        if (pool.SelfCheckMinutes < PoolConfig.MinSelfCheckMinutes)
        {
            problems.Add($"pool.selfCheckMinutes is {pool.SelfCheckMinutes}. Use a number of {PoolConfig.MinSelfCheckMinutes} or more.");
        }

        if (config.Triage is { AutoRetriageMax: < 0 } triage)
        {
            problems.Add($"triage.autoRetriageMax is {triage.AutoRetriageMax}. Use 0 (none) or a positive number.");
        }

        if (pool.MaxWaitingForYou < 0)
        {
            problems.Add($"pool.maxWaitingForYou is {pool.MaxWaitingForYou}. Use 0 (off) or a positive number.");
        }

        if (pool.MaxTasksInFlight < 0)
        {
            problems.Add($"pool.maxTasksInFlight is {pool.MaxTasksInFlight}. Use 0 (off) or a positive number.");
        }

        if (pool.TaskSignalNoCommitHours < PoolConfig.MinTaskSignalNoCommitHours)
        {
            problems.Add($"pool.taskSignalNoCommitHours is {pool.TaskSignalNoCommitHours}. Use a number of {PoolConfig.MinTaskSignalNoCommitHours} or more.");
        }

        if (!PoolOverlapModes.All.Contains(pool.Overlap ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"pool.overlap is \"{pool.Overlap}\". Use one of: {string.Join(", ", PoolOverlapModes.All)}.");
        }

        if (pool.SerialPaths is null)
        {
            problems.Add("pool.serialPaths is missing. Remove it to use the defaults.");
        }

        if (pool.Triage is null)
        {
            problems.Add("pool.triage is missing. Remove it to use the defaults.");
        }
        else if (pool.Triage.Concurrency < 1)
        {
            problems.Add($"pool.triage.concurrency is {pool.Triage.Concurrency}. Use a number of 1 or more.");
        }

        if (pool.Resources is null)
        {
            problems.Add("pool.resources is missing. Remove it to use the defaults.");
        }
        else
        {
            if (pool.Resources.MaxCpuPercent is < 1 or > 100)
            {
                problems.Add($"pool.resources.maxCpuPercent is {pool.Resources.MaxCpuPercent}. Use a number from 1 to 100.");
            }

            if (pool.Resources.MaxMemoryPercent is < 1 or > 100)
            {
                problems.Add($"pool.resources.maxMemoryPercent is {pool.Resources.MaxMemoryPercent}. Use a number from 1 to 100.");
            }
        }

        if (pool.Master is null)
        {
            problems.Add("pool.master is missing. Remove it to use the defaults.");
        }
        else
        {
            if (pool.Master.MaxDecisions < 0)
            {
                problems.Add("pool.master.maxDecisions cannot be negative.");
            }

            if (pool.Master.MaxDecisionsPerRun < 0)
            {
                problems.Add("pool.master.maxDecisionsPerRun cannot be negative. It is the old name of maxDecisions: remove it and set maxDecisions.");
            }

            if (pool.Master.DecisionWindowHours is < 1 or > 168)
            {
                problems.Add($"pool.master.decisionWindowHours is {pool.Master.DecisionWindowHours}. Use a number of hours from 1 to 168.");
            }
        }

        foreach (var category in pool.Master?.StayHuman ?? [])
        {
            if (!PoolCategories.All.Contains(category, StringComparer.Ordinal))
            {
                problems.Add($"pool.master.stayHuman entry \"{category}\" is unknown. Use any of: {string.Join(", ", PoolCategories.All)}.");
            }
        }

        if (pool.OnFailure is null)
        {
            problems.Add("pool.onFailure is missing. Remove it to use the defaults.");
        }
        else
        {
            if (pool.OnFailure.Retries is < 0 or > 3)
            {
                problems.Add("pool.onFailure.retries must be from 0 to 3.");
            }

            if (!string.Equals(pool.OnFailure.Then, PoolFailureActions.Park, StringComparison.Ordinal))
            {
                problems.Add($"pool.onFailure.then is \"{pool.OnFailure.Then}\". The only value is \"{PoolFailureActions.Park}\".");
            }

            foreach (var (key, row) in pool.OnFailure.Steps ?? new Dictionary<string, StepRetryPolicy>())
            {
                if (!Enum.GetValues<StepFailureKind>().Any(k => string.Equals(PoolFailureConfig.KeyOf(k), key, StringComparison.Ordinal)))
                {
                    problems.Add($"pool.onFailure.steps has an unknown kind \"{key}\". Use any of: {string.Join(", ", Enum.GetValues<StepFailureKind>().Select(PoolFailureConfig.KeyOf))}.");
                }
                else if (row is null)
                {
                    problems.Add($"pool.onFailure.steps.{key} is empty. Remove it to use the defaults.");
                }
                else
                {
                    if (row.Retries is < 0 or > PoolFailureConfig.MaxRetries)
                    {
                        problems.Add($"pool.onFailure.steps.{key}.retries must be from 0 to {PoolFailureConfig.MaxRetries}.");
                    }

                    if (row.WaitMinutes is < 1)
                    {
                        problems.Add($"pool.onFailure.steps.{key}.waitMinutes must be at least 1.");
                    }
                }
            }

            if (pool.OnFailure.PauseMinutes < 1)
            {
                problems.Add("pool.onFailure.pauseMinutes must be at least 1.");
            }

            if (pool.OnFailure.MaxHelperPauses is < 0 or > PoolFailureConfig.MaxHelperPausesLimit)
            {
                problems.Add($"pool.onFailure.maxHelperPauses must be from 0 to {PoolFailureConfig.MaxHelperPausesLimit}.");
            }
        }

        if (pool.Retry is null)
        {
            problems.Add("pool.retry is missing. Remove it to use the defaults.");
        }

        foreach (var category in pool.AlwaysAsk ?? [])
        {
            if (!PoolCategories.All.Contains(category, StringComparer.Ordinal))
            {
                problems.Add($"pool.alwaysAsk entry \"{category}\" is unknown. Use any of: {string.Join(", ", PoolCategories.All)}.");
            }
        }

        if (pool.Budget is null)
        {
            problems.Add("pool.budget is missing. Remove it to use the defaults.");
        }
        else
        {
            if (pool.Budget.MaxAgentRuns is <= 0)
            {
                problems.Add("pool.budget.maxAgentRuns must be greater than 0, or left out for no limit.");
            }

            if (pool.Budget.StopAtUsagePercent is < 1 or > 100)
            {
                problems.Add("pool.budget.stopAtUsagePercent must be from 1 to 100.");
            }

            if (pool.Budget.TaskRuns is <= 0)
            {
                problems.Add("pool.budget.taskRuns must be greater than 0, or null for no run limit per task.");
            }

            if (pool.Budget.TaskHours is <= 0)
            {
                problems.Add("pool.budget.taskHours must be greater than 0, or null for no time limit per task.");
            }
        }

        if (pool.Integration is not { } integration)
        {
            problems.Add("pool.integration is missing. Remove it to use the defaults.");
            return;
        }

        if (!IntegrationVerifyModes.All.Contains(integration.Verify ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"pool.integration.verify is \"{integration.Verify}\". Use one of: {string.Join(", ", IntegrationVerifyModes.All)}.");
        }

        if (!string.Equals(integration.FinalPr, "draft", StringComparison.Ordinal))
        {
            problems.Add($"pool.integration.finalPr is \"{integration.FinalPr}\". The only value is \"draft\": a person marks the final PR ready and merges it.");
        }

        if (!string.IsNullOrWhiteSpace(integration.Branch))
        {
            var branch = integration.Branch.Trim();
            var baseBranch = integration.BaseBranch ?? config.BaseBranch;
            if (!branch.StartsWith(IntegrationConfig.BranchPrefix, StringComparison.Ordinal) || branch.Length == IntegrationConfig.BranchPrefix.Length
                || branch.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || branch.Contains("..", StringComparison.Ordinal))
            {
                problems.Add($"pool.integration.branch \"{integration.Branch}\" must look like \"integration/<name>\", with no spaces.");
            }
            else if (string.Equals(branch, baseBranch, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("pool.integration.branch is the same as the base branch. The pool never merges into the base branch.");
            }
        }
    }

    private static void AddIfNotPositive(List<string> problems, string name, int value)
    {
        if (value <= 0)
        {
            problems.Add($"{name} is {value}. It must be greater than 0.");
        }
    }

    private static void CheckModule(List<string> problems, string name, ModuleConfig? module, IReadOnlyList<string> known)
    {
        if (module is null || string.IsNullOrWhiteSpace(module.Type))
        {
            problems.Add($"{name}.type is missing. Use one of: {string.Join(", ", known)}.");
            return;
        }

        if (!known.Contains(module.Type, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"{name}.type \"{module.Type}\" is unknown. Use one of: {string.Join(", ", known)}.");
            return;
        }

        if (NotAvailableYet.Contains(module.Type, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"{name}.type \"{module.Type}\" is not available yet. Use \"{known[0]}\" for now.");
        }
    }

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
