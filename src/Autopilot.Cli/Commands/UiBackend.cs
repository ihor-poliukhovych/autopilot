using System.CommandLine;
using Autopilot.AzureDevOps;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;
using Autopilot.Web;

namespace Autopilot.Cli.Commands;

/// <summary>Gives the web UI the command line project's code: the doctor checks, project defaults, tracker modules.</summary>
public sealed class UiBackend(CliContext context) : ISetupChecker, IAzureDevOpsProbe, IWorkItemSourceFactory, IClaudeAccount, ILineThreadMirror, IDraftPullRequestReader
{
    /// <summary>The same program name the agent runs start (see <c>ClaudeCodeRunnerOptions</c>).</summary>
    private const string ClaudeExecutable = "claude";

    public async Task<ClaudeAccountView> StatusAsync(CancellationToken ct, string? configFolder = null)
    {
        var status = await Autopilot.ClaudeCode.ClaudeAuth.StatusAsync(ClaudeExecutable, ct, configFolder: configFolder).ConfigureAwait(false);
        var setup = Autopilot.ClaudeCode.ClaudeAuth.Setup(ClaudeExecutable);
        return new ClaudeAccountView(status.LoggedIn, status.Email, status.Subscription, status.Plan, status.Problem,
            setup.Executable, configFolder ?? setup.ConfigFolder, configFolder is null ? setup.ConfigFolderVariable : null, SignInCommandFor(setup, configFolder)) { PlanEnded = status.PlanEnded };
    }

    public ClaudeLoginStart StartLogin(string? configFolder = null)
    {
        var login = Autopilot.ClaudeCode.ClaudeAuth.StartLogin(ClaudeExecutable, configFolder: configFolder);
        var command = SignInCommandFor(Autopilot.ClaudeCode.ClaudeAuth.Setup(ClaudeExecutable), configFolder);
        return new ClaudeLoginStart(login.Started, command, login.Problem, login.Url, login.Hint);
    }

    /// <summary>The command a person runs by hand to sign in: for this process's folder, or for one sign-in folder.</summary>
    private static string SignInCommandFor(Autopilot.ClaudeCode.ClaudeAccountSetup setup, string? configFolder) =>
        configFolder is null
            ? setup.SignInCommand
            : Autopilot.ClaudeCode.ClaudeAuth.SignInCommand(setup.Executable ?? ClaudeExecutable, Autopilot.ClaudeCode.ClaudeAuth.CurrentPlatform,
                Autopilot.ClaudeCode.ClaudeAuth.ForConfigFolder(configFolder));

    public async Task<IReadOnlyList<CheckLine>> RunAsync(SetupCheckRequest request, CancellationToken ct)
    {
        var options = new DoctorOptions
        {
            SkipBuild = request.SkipBuild,
            CheckTools = context.DoctorChecksTools,
            WorktreeRoot = context.WorktreeRoot,
            DataFolder = request.DataFolder,
            BranchRulesReader = context.BranchRulesReader ?? (context.DoctorChecksTools ? new Autopilot.Core.Intake.GhCliBranchRulesReader() : null),
        };
        var results = await DoctorCommand.RunChecksAsync(request.RepositoryFolder, options, TextWriter.Null, ct).ConfigureAwait(false);
        return [.. results.Select(r => new CheckLine(
            r.Status switch
            {
                CheckStatus.Ok => CheckLine.Ok,
                CheckStatus.Fail => CheckLine.Fail,
                CheckStatus.Warn => CheckLine.Warn,
                _ => CheckLine.Skip,
            },
            r.Name,
            r.Detail,
            r.Fix))];
    }

    public Task<AutopilotConfig> DetectDefaultsAsync(string repositoryFolder, string? baseBranch, CancellationToken ct) =>
        InitCommand.BuildDefaultsAsync(repositoryFolder, ct, string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch);

    public async Task<Autopilot.Web.WorkItemPreviewPage> PreviewAsync(ModuleConfig module, string repositoryFolder, int skip, int take, CancellationToken ct)
    {
        try
        {
            using var ado = AzureDevOpsModule.Create(module, repositoryFolder, "main", requireRepository: false, options: context.AzureDevOps);
            var page = await ado.Reader.PreviewAsync(new WorkItemPreviewRequest(null, skip, take, AsImport: true), ct).ConfigureAwait(false);
            return new Autopilot.Web.WorkItemPreviewPage(
                [.. page.Items.Select(i => new Autopilot.Web.WorkItemPreview(i.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), i.Title, i.Type, i.State, i.AssignedTo, i.Url))],
                page.Total, page.Skip, page.Take, page.HasMore, page.Truncated);
        }
        catch (AzureDevOpsSettingsException ex)
        {
            throw new ArgumentException(string.Join(" ", ex.Problems) + AdoFix, ex);
        }
        catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException)
        {
            throw new ArgumentException(ex.Message + AdoFix, ex);
        }
    }

    public async Task<AdoAccount> AccountAsync(ModuleConfig module, string repositoryFolder, CancellationToken ct)
    {
        try
        {
            using var ado = AzureDevOpsModule.Create(module, repositoryFolder, "main", requireRepository: false, options: context.AzureDevOps);
            var user = await ado.Client.GetSignedInUserAsync(ct).ConfigureAwait(false);
            var settings = ado.Settings;
            return new AdoAccount(user.DisplayName, user.UniqueName, settings.QueryTag,
                AzureDevOpsSettings.QueryForTag(settings.QueryTag, settings.DoneStates),
                AzureDevOpsSettings.QueryForAssignee(user.QueryValue, settings.DoneStates));
        }
        catch (AzureDevOpsSettingsException ex)
        {
            throw new ArgumentException(string.Join(" ", ex.Problems) + AdoFix, ex);
        }
        catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException)
        {
            throw new ArgumentException(ex.Message + AdoFix, ex);
        }
    }

    public async Task<TrackerImportReport> ImportAsync(ModuleConfig module, string repositoryFolder, LocalTaskService tasks, int? limit, bool dryRun, string? iteration, CancellationToken ct)
    {
        try
        {
            using var ado = AzureDevOpsModule.Create(module, repositoryFolder, "main", requireRepository: false, options: context.AzureDevOps);
            return await new TrackerImportService(tasks).ImportAsync(ado.WorkItemsIn(iteration), limit, dryRun, ct, ado.Settings.DoneStates).ConfigureAwait(false);
        }
        catch (AzureDevOpsSettingsException ex)
        {
            throw new ArgumentException(string.Join(" ", ex.Problems) + AdoFix, ex);
        }
        catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException)
        {
            throw new ArgumentException(ex.Message + AdoFix, ex);
        }
    }

    /// <summary>
    /// The project's publisher for the knowledge base pull request (ADR 0030): Azure DevOps when it is the project's
    /// publisher, GitHub when the remote origin is on GitHub, else null (the changes then stay uncommitted files).
    /// </summary>
    public async Task<Autopilot.Core.Knowledge.IKbPullRequests?> KbPullRequestsAsync(string repositoryFolder, AutopilotConfig config, CancellationToken ct)
    {
        if (AzureDevOpsModule.IsSelected(config.Modules.Publisher))
        {
            return new LazyAzureDevOpsKbPullRequests(config.Modules.Publisher, repositoryFolder, config.BaseBranch, config.Publisher.Draft);
        }

        var origin = await Autopilot.Core.Git.GitClient.RunAsync(repositoryFolder, ["remote", "get-url", "origin"], ct).ConfigureAwait(false);
        return origin.Succeeded && Autopilot.Core.Analysis.RemoteUrl.Parse("origin", origin.StandardOutput.Trim()).Kind == Autopilot.Core.Analysis.RemoteUrl.GitHub
            ? new Autopilot.Core.Knowledge.GhKbPullRequests(repositoryFolder, draft: config.Publisher.Draft)
            : null;
    }

    /// <summary>Opens the Azure DevOps module for one call, so its HTTP client does not outlive it.</summary>
    private sealed class LazyAzureDevOpsKbPullRequests(ModuleConfig module, string repositoryFolder, string baseBranch, bool draft) : Autopilot.Core.Knowledge.IKbPullRequests
    {
        public Task<Autopilot.Core.Knowledge.KbPullRequest> EnsureDraftAsync(Autopilot.Core.Knowledge.KbPullRequestRequest request, CancellationToken ct) =>
            WithModuleAsync(request.BaseBranch, prs => prs.EnsureDraftAsync(request, ct));

        public Task<bool> IsOpenAsync(int number, CancellationToken ct) =>
            WithModuleAsync(baseBranch, prs => prs.IsOpenAsync(number, ct));

        private async Task<T> WithModuleAsync<T>(string branch, Func<AzureDevOpsKbPullRequests, Task<T>> call)
        {
            try
            {
                using var ado = AzureDevOpsModule.Create(module, repositoryFolder, branch, draftPullRequests: draft);
                return await call(new AzureDevOpsKbPullRequests(ado.PullRequests)).ConfigureAwait(false);
            }
            catch (AzureDevOpsSettingsException ex)
            {
                throw new InvalidOperationException(string.Join(" ", ex.Problems), ex);
            }
            catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException)
            {
                throw new InvalidOperationException(ex.Message, ex);
            }
        }
    }

    /// <summary>Added to a preview or import error. It points to the Azure DevOps fields on the page the person is on (the wizard has no project yet).</summary>
    private const string AdoFix = " To fix it: correct the Azure DevOps values in the task source section on this page and try again (or run: autopilot ado check).";

    private static ModuleConfig? AdoModule(AutopilotConfig config) =>
        AzureDevOpsModule.IsSelected(config.Modules.Publisher) ? config.Modules.Publisher
            : AzureDevOpsModule.IsSelected(config.Modules.WorkItems) ? config.Modules.WorkItems
            : null;

    public bool Handles(AutopilotConfig config) => AdoModule(config) is not null;

    public async Task PostAsync(AutopilotConfig config, string repositoryFolder, int pullRequestId, Autopilot.Core.Diff.LineComment comment, CancellationToken ct)
    {
        var module = AdoModule(config) ?? throw new InvalidOperationException("This project does not use Azure DevOps.");
        try
        {
            using var ado = AzureDevOpsModule.Create(module, repositoryFolder, config.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config), requireRepository: true, context.AzureDevOps);
            await ado.PullRequests.PostLineThreadAsync(pullRequestId, comment.File, comment.Line, comment.Side, comment.Text, comment.Id, ct).ConfigureAwait(false);
        }
        catch (AzureDevOpsSettingsException ex)
        {
            throw new InvalidOperationException(string.Join(" ", ex.Problems), ex);
        }
    }

    /// <summary>
    /// The status of a draft pull request of the project's Azure DevOps repository: active, completed or abandoned. An address that is
    /// not an Azure DevOps pull request ("…/pullrequest/&lt;id&gt;") is null. Throws when Azure DevOps cannot be read.
    /// </summary>
    public async Task<string?> StatusAsync(AutopilotConfig config, string repositoryFolder, string pullRequestUrl, CancellationToken ct)
    {
        var module = AdoModule(config);
        var match = System.Text.RegularExpressions.Regex.Match(pullRequestUrl ?? string.Empty, @"/pullrequest/(\d+)/?(?:[?#].*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (module is null || !match.Success || !int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        try
        {
            using var ado = AzureDevOpsModule.Create(module, repositoryFolder, config.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config), requireRepository: true, context.AzureDevOps);
            return await ado.PullRequests.GetStatusAsync(id, ct).ConfigureAwait(false);
        }
        catch (AzureDevOpsSettingsException ex)
        {
            throw new InvalidOperationException(string.Join(" ", ex.Problems), ex);
        }
    }

    public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks)
    {
        try
        {
            return ProjectServices.CreateModules(repositoryFolder, config, dataFolder, tasks).WorkItems;
        }
        catch (ProjectSetupException ex)
        {
            throw new ArgumentException(ex.Message, ex);
        }
    }
}
