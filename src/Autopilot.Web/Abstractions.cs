using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>One line of a setup check: the same shape as a line of <c>autopilot doctor</c>.</summary>
public sealed record CheckLine(string Status, string Name, string Detail, string? Fix = null)
{
    public const string Ok = "ok";
    public const string Fail = "fail";
    public const string Warn = "warn";
    public const string Skip = "skip";
}

/// <summary>What the checker looks at: the repository and a folder that holds the draft settings.</summary>
public sealed record SetupCheckRequest(string RepositoryFolder, string DataFolder, bool SkipBuild);

/// <summary>
/// Runs the same checks as <c>autopilot doctor</c> and finds defaults for a folder. The web project cannot
/// reference the command line project, so the command line project supplies this.
/// </summary>
public interface ISetupChecker
{
    Task<IReadOnlyList<CheckLine>> RunAsync(SetupCheckRequest request, CancellationToken ct);

    Task<AutopilotConfig> DetectDefaultsAsync(string repositoryFolder, string? baseBranch, CancellationToken ct);
}

/// <summary>One work item of the preview, as the wizard shows it.</summary>
public sealed record WorkItemPreview(string Id, string Title, string? Type, string? State, string? AssignedTo, string? Url);

/// <summary>One page of the preview: the items, how many the query matches and whether there is a next page.</summary>
public sealed record WorkItemPreviewPage(IReadOnlyList<WorkItemPreview> Items, int Total, int Skip, int Take, bool HasMore, bool Truncated);

/// <summary>
/// The signed-in Azure DevOps account and the two built-in queries of the draft: <paramref name="TagQuery"/> selects the
/// items tagged <paramref name="Tag"/>, <paramref name="AssignedQuery"/> the items assigned to this account.
/// </summary>
public sealed record AdoAccount(string DisplayName, string? UniqueName, string Tag, string TagQuery, string AssignedQuery);

/// <summary>Reads work items from Azure DevOps for the wizard's preview, from the settings of the draft. Changes nothing.</summary>
public interface IAzureDevOpsProbe
{
    Task<WorkItemPreviewPage> PreviewAsync(ModuleConfig module, string repositoryFolder, int skip, int take, CancellationToken ct);

    /// <summary>Who the sign-in of these settings is.</summary>
    Task<AdoAccount> AccountAsync(ModuleConfig module, string repositoryFolder, CancellationToken ct);

    /// <summary>
    /// Runs the module's query (read only), narrowed to <paramref name="iteration"/> when one is given, and imports the
    /// items as local tasks; with <paramref name="dryRun"/> only counts.
    /// </summary>
    Task<TrackerImportReport> ImportAsync(ModuleConfig module, string repositoryFolder, LocalTaskService tasks, int? limit, bool dryRun, string? iteration, CancellationToken ct);
}

/// <summary>
/// The Claude Code account of this computer: the one every agent run uses. Never holds a token. The last four say
/// what the agents use: the program, the config folder, the variable that set it (null: the default folder) and the
/// command that signs in for that folder.
/// </summary>
public sealed record ClaudeAccountView(
    bool LoggedIn, string? Email, string? Subscription, string? Plan, string? Problem,
    string? Executable = null, string? ConfigFolder = null, string? ConfigFolderVariable = null, string? SignInCommand = null)
{
    /// <summary>The login is there, but its plan ended or a payment is due (ADR 0348).</summary>
    public bool PlanEnded { get; init; }

    public static readonly ClaudeAccountView NotAvailable = new(false, null, null, null, "This build cannot read the Claude Code sign-in.");
}

/// <summary>The answer to "sign in again": whether the sign-in window opened, the command to run by hand, and why not.</summary>
public sealed record ClaudeLoginStart(bool Started, string Command, string? Problem, string? Url = null, string? Hint = null);

/// <summary>Reads the Claude Code sign-in and opens a new sign-in. The command line project supplies it.</summary>
public interface IClaudeAccount
{
    /// <summary>The sign-in of the default config folder, or of <paramref name="configFolder"/> (one sign-in of ADR 0074).</summary>
    Task<ClaudeAccountView> StatusAsync(CancellationToken ct, string? configFolder = null);

    /// <summary>Opens the login for this process's folder, or for <paramref name="configFolder"/>, leaving every other sign-in as it is.</summary>
    ClaudeLoginStart StartLogin(string? configFolder = null);
}

/// <summary>
/// Puts a line comment on the pull request of a run as a thread. Only the tracker that has writeback code handles it (Azure DevOps);
/// the command line project supplies it. <see cref="PostAsync"/> is safe to repeat for the same comment and throws when it fails.
/// </summary>
public interface ILineThreadMirror
{
    bool Handles(AutopilotConfig config);

    Task PostAsync(AutopilotConfig config, string repositoryFolder, int pullRequestId, Autopilot.Core.Diff.LineComment comment, CancellationToken ct);
}

/// <summary>Builds the work item source of a project (the local tasks, the task files or a tracker).</summary>
public interface IWorkItemSourceFactory
{
    IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks);
}

/// <summary>The program that detached jobs and the night schedule start, as a file and its leading arguments.</summary>
public sealed record ProgramInfo(string File, IReadOnlyList<string> Arguments);
