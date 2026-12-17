using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;

namespace Autopilot.AzureDevOps;

/// <summary>Test seams for <see cref="AzureDevOpsModule.Create"/>. Leave null in real use.</summary>
public sealed record AzureDevOpsModuleOptions
{
    /// <summary>HTTP handler (tests pass a fake one). Default: a new <see cref="HttpClientHandler"/>.</summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>Token provider. Default: from the <c>auth</c> and <c>tokenVariable</c> settings.</summary>
    public IAzureDevOpsTokenProvider? Tokens { get; init; }

    /// <summary>Environment lookup for the PAT provider.</summary>
    public Func<string, string?>? EnvironmentLookup { get; init; }

    /// <summary>Delay used between retries.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    public IGitPusher? Pusher { get; init; }

    /// <summary>
    /// False when the project has a <c>sync.writeBack</c> setting: triage then no longer posts the fixed triage comment, and the
    /// comment of the <c>triaged</c> write-back rule is the only one (ADR 0137). Default true: a project without the setting is unchanged.
    /// </summary>
    public bool LegacyTriageComment { get; init; } = true;

    /// <summary>True to read the token from the Azure CLI whatever the <c>auth</c> setting says (<c>autopilot ado mcp</c>).</summary>
    public bool UseAzureCli { get; init; }
}

/// <summary>
/// Builds the Azure DevOps work item source, publisher and doctor from one settings block.
/// Owns the HTTP client; dispose it when the command ends.
/// </summary>
public sealed class AzureDevOpsModule : IDisposable
{
    /// <summary>The value of <c>modules.workItems.type</c> / <c>modules.publisher.type</c> that selects this module.</summary>
    public const string TypeName = "azure-devops";

    private readonly HttpClient _http;
    private readonly string _projectRoot;
    private readonly string _baseBranch;
    private readonly string _branchPrefix;
    private readonly IGitPusher? _pusher;

    private AzureDevOpsModule(HttpClient http, AzureDevOpsClient client, AzureDevOpsSettings settings, string projectRoot, string baseBranch, string branchPrefix, IGitPusher? pusher, IReadOnlyList<string>? otherTargetBranches)
    {
        _http = http;
        Client = client;
        Settings = settings;
        _projectRoot = projectRoot;
        _baseBranch = baseBranch;
        _branchPrefix = branchPrefix;
        _pusher = pusher;
        WorkItems = new AzureDevOpsWorkItemSource(client, settings);
        Doctor = new AzureDevOpsDoctor(client, settings, baseBranch, otherTargetBranches);
        Reader = new AzureDevOpsReader(client, settings);
        Writeback = new AzureDevOpsWriteback(client, settings);
        PullRequests = new AzureDevOpsPullRequests(client, settings);
        Checks = new AzureDevOpsConnectionChecker(client, settings, baseBranch);
    }

    public AzureDevOpsSettings Settings { get; }

    public AzureDevOpsClient Client { get; }

    public IWorkItemSource WorkItems { get; }

    /// <summary>The work items of the configured query, narrowed to <paramref name="iteration"/> when one is given.</summary>
    public IWorkItemSource WorkItemsIn(string? iteration) =>
        new AzureDevOpsWorkItemSource(Client, Settings with { Query = WiqlIteration.Apply(Settings.Query, iteration) });

    public AzureDevOpsDoctor Doctor { get; }

    /// <summary>Preview of the query and full detail of one work item.</summary>
    public IAzureDevOpsReader Reader { get; }

    /// <summary>Tags, comments, states, assignee and pull request links on work items. Safe to repeat.</summary>
    public IAzureDevOpsWriteback Writeback { get; }

    /// <summary>Pull requests (needs the "repository" setting). Cannot mark ready or complete.</summary>
    public IAzureDevOpsPullRequests PullRequests { get; }

    /// <summary>The tracker-neutral pull request connector (ADR 0206) over <see cref="PullRequests"/>.</summary>
    public IPullRequestConnector PullRequestConnector => new AzureDevOpsPullRequestConnector(PullRequests);

    /// <summary>Connection checks for doctor and for a setup wizard.</summary>
    public IAzureDevOpsConnectionChecker Checks { get; }

    /// <summary>The pull request publisher. Throws <see cref="AzureDevOpsSettingsException"/> when "repository" is not set.</summary>
    public IPublisher CreatePublisher() =>
        new AzureDevOpsPublisher(Client, Settings, _projectRoot, _baseBranch, _branchPrefix, _pusher);

    /// <summary>True when <paramref name="module"/> selects Azure DevOps.</summary>
    public static bool IsSelected(ModuleConfig module) =>
        module is not null && (string.Equals(module.Type, TypeName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(module.Type, "azuredevops", StringComparison.OrdinalIgnoreCase)
            || string.Equals(module.Type, "ado", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Validates the settings (every missing or wrong value in one <see cref="AzureDevOpsSettingsException"/>)
    /// and builds the module.
    /// </summary>
    /// <param name="requireRepository">True when the publisher will be used; then "repository" must be set.</param>
    /// <param name="draftPullRequests">The project's <c>publisher.draft</c>.</param>
    /// <param name="otherTargetBranches">Branches besides <paramref name="baseBranch"/> that pull requests target; doctor checks the reviewer policy of each.</param>
    public static AzureDevOpsModule Create(
        ModuleConfig module,
        string projectRoot,
        string baseBranch,
        string branchPrefix = "autopilot/",
        bool requireRepository = true,
        AzureDevOpsModuleOptions? options = null,
        string? projectRemote = null,
        bool draftPullRequests = true,
        IReadOnlyList<string>? otherTargetBranches = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchPrefix);
        options ??= new AzureDevOpsModuleOptions();

        var settings = AzureDevOpsSettings.FromModule(module, requireRepository, projectRemote, projectRoot) with { LegacyTriageComment = options.LegacyTriageComment, DraftPullRequests = draftPullRequests };
        var http = options.Handler is null
            ? new HttpClient(Autopilot.Core.Net.OutboundHostGuard.NoRedirectHandler(), disposeHandler: true)
            : new HttpClient(options.Handler, disposeHandler: false);
        IAzureDevOpsTokenProvider tokens = options.Tokens ?? (options.UseAzureCli ? AzureDevOpsAuth.AzureCli : settings.Auth) switch
        {
            AzureDevOpsAuth.AzureCli => new AzureCliTokenProvider(settings.AzureConfigDir),
            AzureDevOpsAuth.ServicePrincipal => new ServicePrincipalTokenProvider(
                http, settings.TenantVariable, settings.ClientIdVariable, settings.ClientSecretVariable, options.EnvironmentLookup),
            _ => new EnvironmentTokenProvider(settings.TokenVariable, options.EnvironmentLookup),
        };

        http.Timeout = TimeSpan.FromSeconds(100);
        var client = new AzureDevOpsClient(http, settings.OrganizationUrl, settings.Project, tokens, options.Delay);
        return new AzureDevOpsModule(http, client, settings, Path.GetFullPath(projectRoot), baseBranch, branchPrefix, options.Pusher, otherTargetBranches);
    }

    public void Dispose() => _http.Dispose();
}
