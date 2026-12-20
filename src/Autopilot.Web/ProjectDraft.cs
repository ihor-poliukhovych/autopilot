using Autopilot.Core.Config;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed record AdoDraft
{
    public string OrganizationUrl { get; init; } = string.Empty;
    public string Project { get; init; } = string.Empty;
    public string Repository { get; init; } = string.Empty;
    public string Query { get; init; } = string.Empty;
    public string Auth { get; init; } = "pat";

    /// <summary>The stored tag of the built-in query, so the page can show it. Read only: saving ignores it. Empty before Azure DevOps is set up.</summary>
    public string QueryTag { get; init; } = string.Empty;

    public string TokenVariable { get; init; } = "AUTOPILOT_ADO_PAT";
    public string TenantVariable { get; init; } = "AUTOPILOT_ADO_TENANT_ID";
    public string ClientIdVariable { get; init; } = "AUTOPILOT_ADO_CLIENT_ID";
    public string ClientSecretVariable { get; init; } = "AUTOPILOT_ADO_CLIENT_SECRET";
}

/// <summary>
/// One role's settings. <paramref name="AllowedCommands"/> null keeps the saved list. <paramref name="MaxToolCalls"/> is the hard ceiling;
/// <paramref name="StallCalls"/> is the stall check (null or 0 keeps the saved value); <paramref name="TimeoutMinutes"/> is the run
/// timeout (null keeps the saved value, 0 or the role's default clears it to the default).
/// </summary>
public sealed record RoleDraft(string? Model, int MaxToolCalls, IReadOnlyList<string>? AllowedCommands = null, int? StallCalls = null, int? TimeoutMinutes = null);

public sealed record IdentityDraft(string Name, string Email);

/// <summary>
/// Everything the setup wizard and the settings page edit, as one object. Only names of environment
/// variables appear here, never their values.
/// </summary>
public sealed record ProjectDraft
{
    public string Key { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string RepositoryFolder { get; init; } = string.Empty;
    public string BaseBranch { get; init; } = "main";

    /// <summary>The remote the person set (config key <c>remote</c>). Null or empty keeps the saved value: a save never writes a remote nobody chose (ADR 0145).</summary>
    public string? Remote { get; init; }

    public string BuildCommand { get; init; } = string.Empty;
    public string TestCommand { get; init; } = string.Empty;
    public IReadOnlyList<string> WritablePaths { get; init; } = [];
    public IReadOnlyList<string> RiskPaths { get; init; } = [];
    public IReadOnlyList<string> Context { get; init; } = [];
    public string TaskSource { get; init; } = ProjectRegistry.LocalSource;

    /// <summary>modules.publisher.type: local, azure-devops or github. Null keeps the saved publisher; the task source never sets it.</summary>
    public string? Publisher { get; init; }
    public AdoDraft Ado { get; init; } = new();
    public IdentityDraft Identity { get; init; } = new("Autopilot", "autopilot@localhost");
    public RoleDraft Triage { get; init; } = new(null, RoleConfig.TriageDefault.MaxToolCalls, null, RoleConfig.DefaultStallCalls, RoleConfig.DefaultTimeoutMinutes(AgentRole.Triage));
    public RoleDraft Implementer { get; init; } = new(null, RoleConfig.ImplementerDefault.MaxToolCalls, null, RoleConfig.DefaultStallCalls, RoleConfig.DefaultTimeoutMinutes(AgentRole.Implementer));
    public RoleDraft Reviewer { get; init; } = new(null, RoleConfig.ReviewerDefault.MaxToolCalls, null, RoleConfig.DefaultStallCalls, RoleConfig.DefaultTimeoutMinutes(AgentRole.Reviewer));

    /// <summary>pool.master.model. Null or empty means the claude CLI's default.</summary>
    public string? MasterModel { get; init; }

    // Doubles, so a non-whole number reaches the save check and is named, instead of failing to parse.
    public double MaxFilesChanged { get; init; } = 6;
    public double MaxSourceLinesChanged { get; init; } = 150;
    public bool RequireTestChange { get; init; } = true;

    /// <summary>gate.preset: a name from gate.presets. Null keeps the saved name; empty clears it.</summary>
    public string? GatePreset { get; init; }

    /// <summary>The presets the page offers (gate.presets). Read only: saving ignores it.</summary>
    public IReadOnlyDictionary<string, GatePreset>? GatePresets { get; init; }

    /// <summary>Glob patterns that mark a test file. Null keeps the saved list.</summary>
    public IReadOnlyList<string>? TestPaths { get; init; }

    /// <summary>Branch name template (needs {id}). Null or empty means the default, branchPrefix + {id}.</summary>
    public string? BranchTemplate { get; init; }

    /// <summary>Commit message template. Null or empty means the commit style.</summary>
    public string? CommitTemplate { get; init; }

    /// <summary>Pull request title template. Null or empty means "[autopilot] {title}".</summary>
    public string? PrTitleTemplate { get; init; }

    /// <summary>Task 644: the person chose "Add without a passing build and test". Only POST /projects reads it; it is never saved in the settings: the registry keeps the warning.</summary>
    public bool AddWithoutBuild { get; init; }

    public string Trust { get; init; } = TrustLevels.Ask;

    /// <summary>The id of the project's pipeline (config key <c>pipeline</c>). An unknown id is refused when saving.</summary>
    public string Pipeline { get; init; } = Autopilot.Core.Pipeline.PipelineRegistry.DefaultId;

    /// <summary>Which of the repository's own agent assets a run may see: none (the default), rules or rules+skills.</summary>
    public string RepoAssets { get; init; } = Core.Config.RepoAssets.None;

    /// <summary>Repository agent files selected one by one (config key <c>repoAssetFiles</c>); empty by default.</summary>
    public IReadOnlyList<string> RepoAssetFiles { get; init; } = [];

    /// <summary>
    /// The <c>mcp</c> setting (ADR 0174): servers of the project's .mcp.json and the exact tools per step. Null keeps the saved list;
    /// an empty list removes the setting.
    /// </summary>
    public IReadOnlyList<McpServerAccess>? Mcp { get; init; }

    /// <summary>Always "human": the agent never merges.</summary>
    public string MergeBy => MergeConfig.Human;

    public static ProjectDraft FromConfig(AutopilotConfig config, string key, string displayName, string repositoryFolder, string taskSource)
    {
        var settings = config.Modules.WorkItems.Settings;
        string Get(string name, string fallback = "") => settings.TryGetValue(name, out var v) ? v : fallback;
        return new ProjectDraft
        {
            Key = key,
            DisplayName = displayName,
            RepositoryFolder = repositoryFolder,
            BaseBranch = config.BaseBranch,
            Remote = config.RemoteSetting,
            BuildCommand = config.Commands.Build,
            TestCommand = config.Commands.Test,
            WritablePaths = config.WritablePaths,
            RiskPaths = config.RiskPaths,
            Context = config.Context,
            TaskSource = taskSource,
            Publisher = config.Modules.Publisher.Type,
            Ado = new AdoDraft
            {
                OrganizationUrl = Get("organizationUrl"),
                Project = Get("project"),
                Repository = Get("repository"),
                Query = Get("query"),
                Auth = Get("auth", "pat"),
                QueryTag = taskSource == ProjectRegistry.AzureDevOpsSource ? Get("queryTag", "autopilot") : string.Empty,
                TokenVariable = Get("tokenVariable", "AUTOPILOT_ADO_PAT"),
                TenantVariable = Get("tenantVariable", "AUTOPILOT_ADO_TENANT_ID"),
                ClientIdVariable = Get("clientIdVariable", "AUTOPILOT_ADO_CLIENT_ID"),
                ClientSecretVariable = Get("clientSecretVariable", "AUTOPILOT_ADO_CLIENT_SECRET"),
            },
            Identity = new IdentityDraft(config.Identity?.Name ?? "Autopilot", config.Identity?.Email ?? "autopilot@localhost"),
            Triage = new RoleDraft(config.Roles.Triage.Model, config.Roles.Triage.MaxToolCalls, config.Roles.Triage.AllowedCommands, config.Roles.Triage.StallCalls, (int)config.Roles.Triage.TimeoutFor(AgentRole.Triage).TotalMinutes),
            Implementer = new RoleDraft(config.Roles.Implementer.Model, config.Roles.Implementer.MaxToolCalls, config.Roles.Implementer.AllowedCommands, config.Roles.Implementer.StallCalls, (int)config.Roles.Implementer.TimeoutFor(AgentRole.Implementer).TotalMinutes),
            Reviewer = new RoleDraft(config.Roles.Reviewer.Model, config.Roles.Reviewer.MaxToolCalls, config.Roles.Reviewer.AllowedCommands, config.Roles.Reviewer.StallCalls, (int)config.Roles.Reviewer.TimeoutFor(AgentRole.Reviewer).TotalMinutes),
            MasterModel = config.Pool?.Master?.Model,
            MaxFilesChanged = config.Gate.MaxFilesChanged,
            MaxSourceLinesChanged = config.Gate.MaxSourceLinesChanged,
            RequireTestChange = config.Gate.RequireTestChange,
            GatePreset = config.Gate.Preset ?? string.Empty,
            GatePresets = config.Gate.Presets,
            TestPaths = config.Gate.TestPaths,
            BranchTemplate = config.BranchTemplate,
            CommitTemplate = config.CommitTemplate,
            PrTitleTemplate = config.PrTitleTemplate,
            Trust = config.Trust,
            Pipeline = config.Pipeline,
            RepoAssets = config.RepoAssets,
            RepoAssetFiles = config.RepoAssetFiles,
            Mcp = config.Mcp,
        };
    }

    private static int ToLimit(double value) =>
        double.IsNaN(value) ? 0 : (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);

    /// <summary>
    /// The preset and the two limits of the draft. A limit the project did not set and the person did not touch keeps
    /// following the preset; a number equal to the preset's (or the default) is not written.
    /// </summary>
    private GateConfig GateOf(GateConfig current)
    {
        var preset = GatePreset is null ? current.Preset : (string.IsNullOrWhiteSpace(GatePreset) ? null : GatePreset.Trim());
        var files = ToLimit(MaxFilesChanged);
        var lines = ToLimit(MaxSourceLinesChanged);
        return Core.Gate.GateLimitResolver.DropRedundant(current with
        {
            Preset = preset,
            ConfiguredMaxFilesChanged = current.ConfiguredMaxFilesChanged is null && files == current.MaxFilesChanged ? null : files,
            ConfiguredMaxSourceLinesChanged = current.ConfiguredMaxSourceLinesChanged is null && lines == current.MaxSourceLinesChanged ? null : lines,
        });
    }

    public const string LocalPublisher = "local";
    public const string AzureDevOpsPublisher = "azure-devops";
    public const string GitHubPublisher = "github";

    private static readonly string[] ConnectionKeys =
        ["organizationUrl", "project", "repository", "auth", "tokenVariable", "tenantVariable", "clientIdVariable", "clientSecretVariable"];

    private static bool SameType(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the saved publisher already holds Azure DevOps connection settings.</summary>
    public static bool HasAzureDevOpsPublisher(AutopilotConfig config) =>
        SameType(config.Modules.Publisher.Type, AzureDevOpsPublisher) && config.Modules.Publisher.Settings.ContainsKey("organizationUrl");

    /// <summary>Why a save with this publisher must be refused, or null. Nothing is written when it is not null.</summary>
    public string? PublisherProblem(AutopilotConfig current)
    {
        if (Publisher is null || SameType(Publisher, current.Modules.Publisher.Type))
        {
            return null;
        }

        if (!SameType(Publisher, LocalPublisher) && !SameType(Publisher, AzureDevOpsPublisher) && !SameType(Publisher, GitHubPublisher))
        {
            return $"The publisher must be \"{LocalPublisher}\", \"{AzureDevOpsPublisher}\" or \"{GitHubPublisher}\".";
        }

        return SameType(Publisher, AzureDevOpsPublisher) && TaskSource != ProjectRegistry.AzureDevOpsSource && !HasAzureDevOpsPublisher(current)
            ? "Connect Azure DevOps first: pushing drafts there needs the organization, project and repository."
            : null;
    }

    /// <summary>The saved publisher stays unless the person picked another type; the connection keys follow the edited connection.</summary>
    private ModuleConfig PublisherOf(ModuleConfig saved, Dictionary<string, string>? connection)
    {
        if (string.IsNullOrWhiteSpace(Publisher) || SameType(Publisher, saved.Type))
        {
            if (!SameType(saved.Type, AzureDevOpsPublisher) || connection is null)
            {
                return saved;
            }

            var kept = new Dictionary<string, string>(saved.Settings, StringComparer.Ordinal);
            foreach (var key in ConnectionKeys)
            {
                kept[key] = connection[key];
            }

            return saved with { Settings = kept };
        }

        if (!SameType(Publisher, AzureDevOpsPublisher))
        {
            return SameType(Publisher, LocalPublisher) ? new ModuleConfig { Type = LocalPublisher }
                : SameType(Publisher, GitHubPublisher) ? new ModuleConfig { Type = GitHubPublisher } : saved;
        }

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in ConnectionKeys.Where(_ => connection is not null))
        {
            settings[key] = connection![key];
        }

        foreach (var (name, value) in saved.Settings)
        {
            settings.TryAdd(name, value);
        }

        return new ModuleConfig { Type = AzureDevOpsPublisher, Settings = settings };
    }

    /// <summary>Applies the draft onto<paramref name="current"/>; settings the draft does not cover are kept.</summary>
    public AutopilotConfig ApplyTo(AutopilotConfig current)
    {
        static string? Model(string? m) => string.IsNullOrWhiteSpace(m) ? null : m.Trim();
        // Not sent keeps the saved value; 0, or the role's own default, clears it, so the default can change later.
        static int? Timeout(int? sent, AgentRole role, int? saved) =>
            sent is null ? saved : sent <= 0 || sent == RoleConfig.DefaultTimeoutMinutes(role) ? null : sent;
        static string? Template(string? t) => string.IsNullOrWhiteSpace(t) ? null : t.Trim();
        static IReadOnlyList<string> Clean(IEnumerable<string> lines) =>
            [.. lines.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal)];

        ModuleConfig workItems;
        Dictionary<string, string>? connection = null;
        if (TaskSource == ProjectRegistry.AzureDevOpsSource)
        {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["organizationUrl"] = Ado.OrganizationUrl.Trim(),
                ["project"] = Ado.Project.Trim(),
                ["repository"] = Ado.Repository.Trim(),
                ["auth"] = Ado.Auth.Trim(),
                ["tokenVariable"] = Ado.TokenVariable.Trim(),
                ["tenantVariable"] = Ado.TenantVariable.Trim(),
                ["clientIdVariable"] = Ado.ClientIdVariable.Trim(),
                ["clientSecretVariable"] = Ado.ClientSecretVariable.Trim(),
            };
            connection = new Dictionary<string, string>(settings, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(Ado.Query))
            {
                settings["query"] = Ado.Query.Trim();
            }

            // Keep settings the page does not show (remote, tagPrefix, recordTriage, ...). The query is on the page: empty
            // means the built-in one, so a saved text is not brought back.
            foreach (var (name, value) in current.Modules.WorkItems.Settings)
            {
                if (!name.Equals("query", StringComparison.OrdinalIgnoreCase))
                {
                    settings.TryAdd(name, value);
                }
            }

            // A project that is only now set up gets its own tag; a set-up one keeps what it stores (or the code default).
            var setUp = current.Modules.WorkItems.Type?.ToLowerInvariant() is "azure-devops" or "azuredevops" or "ado";
            if (!setUp && Key.Length > 0)
            {
                settings.TryAdd("queryTag", "autopilot-" + Key);
            }

            workItems = new ModuleConfig { Type = "azure-devops", Settings = settings };
        }
        else
        {
            workItems = new ModuleConfig { Type = "local" };
        }

        var publisher = PublisherOf(current.Modules.Publisher, connection);

        return current with
        {
            BaseBranch = BaseBranch.Trim(),
            RemoteSetting = string.IsNullOrWhiteSpace(Remote) ? current.RemoteSetting : Remote.Trim(),
            Commands = current.Commands with { Build = BuildCommand.Trim(), Test = TestCommand.Trim() },
            WritablePaths = Clean(WritablePaths),
            RiskPaths = Clean(RiskPaths),
            Context = Clean(Context),
            Identity = new IdentityConfig { Name = Identity.Name.Trim(), Email = Identity.Email.Trim() },
            // Null leaves the saved template alone; an empty value clears it (the default applies).
            BranchTemplate = BranchTemplate is null ? current.BranchTemplate : Template(BranchTemplate),
            CommitTemplate = CommitTemplate is null ? current.CommitTemplate : Template(CommitTemplate),
            PrTitleTemplate = PrTitleTemplate is null ? current.PrTitleTemplate : Template(PrTitleTemplate),
            Trust = Trust,
            Pipeline = Pipeline?.Trim() ?? string.Empty,
            Mcp = Mcp is null ? current.Mcp : Mcp.Count == 0 ? null : Mcp,
            RepoAssets = RepoAssets,
            RepoAssetFiles = [.. (RepoAssetFiles ?? []).Select(Core.Config.RepoAssets.NormalizeFilePath).Where(f => f.Length > 0).Distinct(StringComparer.Ordinal)],
            Gate = GateOf(current.Gate) with
            {
                RequireTestChange = RequireTestChange,
                TestPaths = TestPaths is null ? current.Gate.TestPaths : Clean(TestPaths),
            },
            Roles = current.Roles with
            {
                Triage = current.Roles.Triage with { Model = Model(Triage.Model), MaxToolCalls = Triage.MaxToolCalls, StallCalls = Triage.StallCalls is > 0 ? Triage.StallCalls.Value : current.Roles.Triage.StallCalls, TimeoutMinutes = Timeout(Triage.TimeoutMinutes, AgentRole.Triage, current.Roles.Triage.TimeoutMinutes), AllowedCommands = Triage.AllowedCommands is null ? current.Roles.Triage.AllowedCommands : Clean(Triage.AllowedCommands) },
                Implementer = current.Roles.Implementer with { Model = Model(Implementer.Model), MaxToolCalls = Implementer.MaxToolCalls, StallCalls = Implementer.StallCalls is > 0 ? Implementer.StallCalls.Value : current.Roles.Implementer.StallCalls, TimeoutMinutes = Timeout(Implementer.TimeoutMinutes, AgentRole.Implementer, current.Roles.Implementer.TimeoutMinutes), AllowedCommands = Implementer.AllowedCommands is null ? current.Roles.Implementer.AllowedCommands : Clean(Implementer.AllowedCommands) },
                Reviewer = current.Roles.Reviewer with { Model = Model(Reviewer.Model), MaxToolCalls = Reviewer.MaxToolCalls, StallCalls = Reviewer.StallCalls is > 0 ? Reviewer.StallCalls.Value : current.Roles.Reviewer.StallCalls, TimeoutMinutes = Timeout(Reviewer.TimeoutMinutes, AgentRole.Reviewer, current.Roles.Reviewer.TimeoutMinutes), AllowedCommands = Reviewer.AllowedCommands is null ? current.Roles.Reviewer.AllowedCommands : Clean(Reviewer.AllowedCommands) },
            },
            Modules = current.Modules with { WorkItems = workItems, Publisher = publisher },
            Pool = (current.Pool ?? new PoolConfig()) with
            {
                Master = ((current.Pool ?? new PoolConfig()).Master ?? new PoolMasterConfig()) with { Model = Model(MasterModel) },
            },
        };
    }
}
