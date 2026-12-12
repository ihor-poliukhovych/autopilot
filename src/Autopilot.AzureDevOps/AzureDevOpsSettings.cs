using Autopilot.Core.Config;

namespace Autopilot.AzureDevOps;

/// <summary>How the module gets its token.</summary>
public enum AzureDevOpsAuth
{
    /// <summary>A personal access token from a user environment variable.</summary>
    Pat,

    /// <summary>An access token from the Azure CLI (<c>az account get-access-token</c>).</summary>
    AzureCli,

    /// <summary>A Microsoft Entra service principal (client credentials); tenant, client id and secret come from environment variables.</summary>
    ServicePrincipal,
}

/// <summary>Where triage results go when the work items come from Azure DevOps.</summary>
public enum TriageRecording
{
    /// <summary>A triage tag and a comment on the work item, plus the local files (the default).</summary>
    Remote,

    /// <summary>Only the local files in <c>.autopilot/out/triage/</c>; nothing is written to Azure DevOps.</summary>
    Local,
}

/// <summary>
/// Settings of the Azure DevOps module, read from <c>modules.workItems.settings</c> or
/// <c>modules.publisher.settings</c> in <c>autopilot.json</c>. Both blocks use the same keys.
/// </summary>
public sealed record AzureDevOpsSettings
{
    public const string DefaultTokenVariable = "AUTOPILOT_ADO_PAT";
    public const string DefaultRemote = "origin";
    public const string DefaultTagPrefix = "autopilot:";
    public const string RequiredTokenVariablePrefix = "AUTOPILOT_";
    public const int DefaultMaxItems = 50;
    public const int MaxMaxItems = 500;
    public const string DefaultTenantVariable = "AUTOPILOT_ADO_TENANT_ID";
    public const string DefaultClientIdVariable = "AUTOPILOT_ADO_CLIENT_ID";
    public const string DefaultClientSecretVariable = "AUTOPILOT_ADO_CLIENT_SECRET";

    /// <summary>The tag a person adds to a work item so that the default query picks it up.</summary>
    public const string DefaultQueryTag = "autopilot";

    /// <summary>Open items in the project tagged "autopilot", newest first. The client asks for at most 50.</summary>
    public static string DefaultQuery => QueryForTag(DefaultQueryTag);

    /// <summary>The tag a newly set-up Azure DevOps project stores as <c>queryTag</c>, so two projects on one Azure DevOps project never share items.</summary>
    public static string QueryTagFor(string projectKey) => DefaultQueryTag + "-" + projectKey;

    /// <summary>The built-in query for the given tag (<c>queryTag</c> setting), without the finished states.</summary>
    public static string QueryForTag(string tag, IReadOnlyCollection<string>? doneStates = null) =>
        OpenItemsQuery("[System.Tags] CONTAINS " + Quote(tag), doneStates);

    /// <summary>The open items assigned to one identity, written out (never <c>@Me</c>), so another sign-in selects the same items.</summary>
    public static string QueryForAssignee(string identity, IReadOnlyCollection<string>? doneStates = null) =>
        OpenItemsQuery("[System.AssignedTo] = " + Quote(identity), doneStates);

    private static string OpenItemsQuery(string condition, IReadOnlyCollection<string>? doneStates)
    {
        var states = doneStates is { Count: > 0 } ? doneStates : Autopilot.Core.Tasks.TrackerDoneStates.BuiltIn;
        return "SELECT [System.Id] FROM WorkItems " +
            "WHERE [System.TeamProject] = @project " +
            "AND [System.State] NOT IN (" + string.Join(", ", states.Select(Quote)) + ") " +
            "AND " + condition + " " +
            "ORDER BY [System.CreatedDate] DESC";
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>For example <c>https://dev.azure.com/contoso</c>, without a trailing slash.</summary>
    public required Uri OrganizationUrl { get; init; }

    /// <summary>Project name or id.</summary>
    public required string Project { get; init; }

    /// <summary>Repository name or id. Needed by the publisher and the repository checks.</summary>
    public string? Repository { get; init; }

    public string Remote { get; init; } = DefaultRemote;

    public string Query { get; init; } = DefaultQuery;

    /// <summary>
    /// The tag the built-in query selects (<c>queryTag</c>). The default for new projects is <see cref="DefaultQueryTag"/>;
    /// a project that stores another tag, such as an older <c>dev-autopilot</c>, keeps it. Ignored when <c>query</c> is set.
    /// </summary>
    public string QueryTag { get; init; } = DefaultQueryTag;

    public string TagPrefix { get; init; } = DefaultTagPrefix;

    public AzureDevOpsAuth Auth { get; init; } = AzureDevOpsAuth.Pat;

    /// <summary>How many items the configured query may return at most (the WIQL <c>$top</c>).</summary>
    public int MaxItems { get; init; } = DefaultMaxItems;

    /// <summary>Work item state to move to for each <see cref="WorkflowEvent"/>. An event that is not listed changes no state.</summary>
    public IReadOnlyDictionary<WorkflowEvent, string> StateMap { get; init; } = new Dictionary<WorkflowEvent, string>();

    /// <summary>
    /// Work item states that mean the work is finished (<c>doneStates</c>, ADR 0078). An item in one of them is left out of
    /// the list of open items and its imported copy is closed. Empty (the default): the built-in list
    /// (<see cref="Autopilot.Core.Tasks.TrackerDoneStates.BuiltIn"/>) is used, ADR 0115.
    /// </summary>
    public IReadOnlyList<string> DoneStates { get; init; } = [];

    /// <summary>
    /// True when <paramref name="state"/> is one of <see cref="DoneStates"/>, or of the built-in list when none are set;
    /// letter case and surrounding spaces do not count.
    /// </summary>
    public bool IsDoneState(string? state) => Autopilot.Core.Tasks.TrackerDoneStates.IsDone(state, DoneStates);

    /// <summary>One line for doctor: which states count as finished.</summary>
    public string DoneStatesDescription => DoneStates.Count == 0
        ? $"not set: the built-in states ({string.Join(", ", Autopilot.Core.Tasks.TrackerDoneStates.BuiltIn)}) are finished and are not listed as open (set \"doneStates\", for example [\"Closed\", \"Removed\", \"Resolved\", \"Rejected\"], to name your own)"
        : $"items in state {string.Join(", ", DoneStates)} are finished: they are not listed as open, not triaged and not run";

    /// <summary>
    /// The Azure CLI config folder (<c>azureConfigDir</c>), passed to every az run as AZURE_CONFIG_DIR. An absolute path, with a
    /// leading ~ already expanded. Null (the default): az uses ~/.azure.
    /// </summary>
    public string? AzureConfigDir { get; init; }

    /// <summary>One line for doctor: the Azure CLI config folder in use.</summary>
    public string AzureConfigDirDescription => AzureConfigDir is null
        ? $"default {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".azure")} (set \"azureConfigDir\" to give this project its own az sign-in)"
        : $"{AzureConfigDir} (sign in with: set AZURE_CONFIG_DIR to it, then az login)";

    public string TokenVariable { get; init; } = DefaultTokenVariable;

    /// <summary>For <see cref="AzureDevOpsAuth.ServicePrincipal"/>: names of the variables, never their values.</summary>
    public string TenantVariable { get; init; } = DefaultTenantVariable;

    public string ClientIdVariable { get; init; } = DefaultClientIdVariable;

    public string ClientSecretVariable { get; init; } = DefaultClientSecretVariable;

    /// <summary>
    /// <c>remote</c> (default): triage writes a tag and a comment on the work item. <c>local</c>: triage
    /// results stay in <c>.autopilot/out/triage/</c> and nothing is written to Azure DevOps.
    /// </summary>
    public TriageRecording RecordTriage { get; init; } = TriageRecording.Remote;

    /// <summary>
    /// True (default) when triage also posts the fixed triage comment. False for a project that has a <c>sync.writeBack</c> setting:
    /// the tag is still set, and the comment is the one of the <c>triaged</c> write-back rule, or none (ADR 0137). Not read from the module block.
    /// </summary>
    public bool LegacyTriageComment { get; init; } = true;

    /// <summary>The project's <c>publisher.draft</c>: false opens normal pull requests. Default true.</summary>
    public bool DraftPullRequests { get; init; } = true;

    /// <summary>True when the query is the built-in one, so <see cref="DefaultQueryTag"/> is the tag that selects items.</summary>
    public bool UsesDefaultQuery => string.Equals(Query, QueryForTag(QueryTag, DoneStates), StringComparison.Ordinal);

    /// <summary>One line for doctor: where triage results go.</summary>
    public string RecordTriageDescription => RecordTriage == TriageRecording.Local
        ? "local: triage results stay in .autopilot/out/triage/; nothing is written to Azure DevOps"
        : LegacyTriageComment
            ? $"remote: triage adds a {TagPrefix}agent-ready or {TagPrefix}needs-human tag and a comment to each work item (set \"recordTriage\": \"local\" to write nothing)"
            : $"remote: triage adds a {TagPrefix}agent-ready or {TagPrefix}needs-human tag; the comment is the one of sync.writeBack (events.triaged), none when it is off (set \"recordTriage\": \"local\" to write nothing)";

    /// <summary>
    /// Reads and checks the settings block. Every problem is listed in one
    /// <see cref="AzureDevOpsSettingsException"/>, in plain words.
    /// </summary>
    public static AzureDevOpsSettings FromModule(ModuleConfig module, bool requireRepository, string? projectRemote = null, string? projectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in module.Settings)
        {
            values[key] = value;
        }

        var problems = new List<string>();
        string? Get(string key) => values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        Uri? organization = null;
        var orgText = Get("organizationUrl");
        if (orgText is null)
        {
            problems.Add("Set \"organizationUrl\" to your organisation's address, for example \"https://dev.azure.com/contoso\".");
        }
        else if (!Uri.TryCreate(orgText.TrimEnd('/'), UriKind.Absolute, out organization)
            || organization.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(organization.Query)
            || !string.IsNullOrEmpty(organization.Fragment)
            || !string.IsNullOrEmpty(organization.UserInfo))
        {
            problems.Add($"\"organizationUrl\" must be an https address such as \"https://dev.azure.com/contoso\", without a query or user name; got \"{orgText}\".");
            organization = null;
        }

        var project = Get("project");
        if (project is null)
        {
            problems.Add("Set \"project\" to the Azure DevOps project name, for example \"Shop\".");
        }

        var repository = Get("repository");
        if (repository is null && requireRepository)
        {
            problems.Add("Set \"repository\" to the name of the Git repository the agent pushes to, for example \"shop-api\".");
        }

        var auth = AzureDevOpsAuth.Pat;
        switch (Get("auth")?.ToLowerInvariant())
        {
            case null:
            case "pat":
                break;
            case "az":
                auth = AzureDevOpsAuth.AzureCli;
                break;
            case "service-principal":
                auth = AzureDevOpsAuth.ServicePrincipal;
                break;
            default:
                problems.Add($"\"auth\" must be \"pat\" (token from a user environment variable), \"az\" (Azure CLI sign-in) or \"service-principal\" (Entra client credentials); got \"{Get("auth")}\".");
                break;
        }

        var azureConfigDir = ParseAzureConfigDir(Get("azureConfigDir"), projectRoot, problems);

        var tokenVariable = Get("tokenVariable") ?? DefaultTokenVariable;
        if (!tokenVariable.StartsWith(RequiredTokenVariablePrefix, StringComparison.Ordinal)
            || tokenVariable.Length == RequiredTokenVariablePrefix.Length
            || !tokenVariable.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            problems.Add($"\"tokenVariable\" must be an environment variable name that starts with {RequiredTokenVariablePrefix} and has only letters, digits and '_', for example \"{DefaultTokenVariable}\"; got \"{tokenVariable}\".");
        }

        string VariableName(string key, string fallback)
        {
            var name = Get(key) ?? fallback;
            if (!name.StartsWith(RequiredTokenVariablePrefix, StringComparison.Ordinal)
                || name.Length == RequiredTokenVariablePrefix.Length
                || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                problems.Add($"\"{key}\" must be an environment variable name that starts with {RequiredTokenVariablePrefix} and has only letters, digits and '_', for example \"{fallback}\"; got \"{name}\". Put the name here, never the value.");
            }

            return name;
        }

        var tenantVariable = VariableName("tenantVariable", DefaultTenantVariable);
        var clientIdVariable = VariableName("clientIdVariable", DefaultClientIdVariable);
        var clientSecretVariable = VariableName("clientSecretVariable", DefaultClientSecretVariable);

        var remote = Get("remote") ?? (string.IsNullOrWhiteSpace(projectRemote) ? DefaultRemote : projectRemote.Trim());
        if (remote.StartsWith('-') || !remote.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
        {
            problems.Add($"\"remote\" must be the name of a git remote such as \"origin\"; got \"{remote}\".");
        }

        var recordTriage = TriageRecording.Remote;
        switch (Get("recordTriage")?.ToLowerInvariant())
        {
            case null:
            case "remote":
                break;
            case "local":
                recordTriage = TriageRecording.Local;
                break;
            default:
                problems.Add($"\"recordTriage\" must be \"remote\" (a tag and a comment on the work item) or \"local\" (only .autopilot/out/triage/, nothing written to Azure DevOps); got \"{Get("recordTriage")}\".");
                break;
        }

        var maxItems = DefaultMaxItems;
        if (Get("maxItems") is { } maxText
            && (!int.TryParse(maxText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out maxItems) || maxItems < 1 || maxItems > MaxMaxItems))
        {
            problems.Add($"\"maxItems\" must be a whole number from 1 to {MaxMaxItems}; got \"{maxText}\".");
            maxItems = DefaultMaxItems;
        }

        var stateMap = ParseStateMap(Get("stateMap"), problems);
        var doneStates = ParseDoneStates(Get("doneStates"), problems);

        var queryTag = Get("queryTag") ?? DefaultQueryTag;
        if (queryTag.Contains('\'', StringComparison.Ordinal) || queryTag.Contains(';', StringComparison.Ordinal))
        {
            problems.Add($"\"queryTag\" must be a single tag without quotes or ';'; got \"{queryTag}\".");
        }

        var tagPrefix = Get("tagPrefix") ?? DefaultTagPrefix;
        if (tagPrefix.Contains(';', StringComparison.Ordinal))
        {
            problems.Add("\"tagPrefix\" cannot contain ';' because Azure DevOps separates tags with it.");
        }

        if (problems.Count > 0)
        {
            throw new AzureDevOpsSettingsException(problems);
        }

        return new AzureDevOpsSettings
        {
            OrganizationUrl = organization!,
            Project = project!,
            Repository = repository,
            Remote = remote,
            Query = Get("query") ?? QueryForTag(queryTag, doneStates),
            QueryTag = queryTag,
            TagPrefix = tagPrefix,
            Auth = auth,
            TokenVariable = tokenVariable,
            TenantVariable = tenantVariable,
            ClientIdVariable = clientIdVariable,
            ClientSecretVariable = clientSecretVariable,
            RecordTriage = recordTriage,
            MaxItems = maxItems,
            StateMap = stateMap,
            DoneStates = doneStates,
            AzureConfigDir = azureConfigDir,
        };
    }

    /// <summary>
    /// Reads <c>azureConfigDir</c>: a leading ~ becomes the user's home folder, the rest must be an absolute path outside the
    /// project folder (so the az token cache never lands in the repository).
    /// </summary>
    internal static string? ParseAzureConfigDir(string? text, string? projectRoot, List<string> problems)
    {
        if (text is null)
        {
            return null;
        }

        var expanded = text;
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            expanded = home.TrimEnd('/', '\\') + text[1..];
        }

        if (!Path.IsPathFullyQualified(expanded))
        {
            problems.Add($"\"azureConfigDir\" must be an absolute folder path (a leading ~ is the home folder), for example \"~/.azure-shop\"; got \"{text}\".");
            return null;
        }

        var full = Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            var root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(full, root, comparison)
                || full.StartsWith(root + Path.DirectorySeparatorChar, comparison)
                || full.StartsWith(root + Path.AltDirectorySeparatorChar, comparison))
            {
                problems.Add($"\"azureConfigDir\" must be outside the project folder, so the az token cache never lands in the repository; got \"{text}\".");
                return null;
            }
        }

        return full;
    }

    /// <summary>
    /// Reads <c>["Closed", "Removed", "Resolved"]</c>: a list of state names, none of them empty. The same name twice
    /// (in any letter case) counts once. Anything else is a problem.
    /// </summary>
    internal static IReadOnlyList<string> ParseDoneStates(string? text, List<string> problems)
    {
        if (text is null)
        {
            return [];
        }

        var states = new List<string>();
        var valid = false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                valid = true;
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    var name = element.ValueKind == System.Text.Json.JsonValueKind.String ? element.GetString()!.Trim() : string.Empty;
                    if (name.Length == 0)
                    {
                        valid = false;
                        break;
                    }

                    if (!states.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        states.Add(name);
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            valid = false;
        }

        if (!valid)
        {
            problems.Add($"\"doneStates\" must be a list of work item state names, none of them empty, for example [\"Closed\", \"Removed\", \"Resolved\"]; got {text}.");
            return [];
        }

        return states;
    }

    /// <summary>
    /// Reads <c>agent-ready=Active; needs-human=New; draft-pr=Resolved</c>: the event names are listed in
    /// <see cref="WorkflowEvents.Names"/>, the state is the exact state name of the work item type.
    /// </summary>
    internal static IReadOnlyDictionary<WorkflowEvent, string> ParseStateMap(string? text, List<string> problems)
    {
        var map = new Dictionary<WorkflowEvent, string>();
        if (text is null)
        {
            return map;
        }

        foreach (var entry in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[1].Length == 0 || !WorkflowEvents.TryParse(parts[0], out var workflowEvent))
            {
                problems.Add($"\"stateMap\" entry \"{entry}\" must look like \"agent-ready=Active\"; the events are {string.Join(", ", WorkflowEvents.Names)}.");
                continue;
            }

            map[workflowEvent] = parts[1];
        }

        return map;
    }
}

/// <summary>The settings block is incomplete or wrong. <see cref="Exception.Message"/> lists every problem.</summary>
public sealed class AzureDevOpsSettingsException(IReadOnlyList<string> problems)
    : Exception("The Azure DevOps settings in .autopilot/autopilot.json need fixing:" + Environment.NewLine
        + string.Join(Environment.NewLine, problems.Select(p => "- " + p)))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}
