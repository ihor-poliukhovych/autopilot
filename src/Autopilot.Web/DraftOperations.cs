using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Web;

/// <summary>Where the drafts of a project go, for the Pool and Settings pages (task 1134).</summary>
/// <param name="Publisher">The publisher type in the settings (local, github, azure-devops).</param>
/// <param name="Pushes">True when the publisher pushes the branch and opens a pull request.</param>
/// <param name="Warning">The warning for a GitHub project whose drafts stay local; null when there is none.</param>
/// <param name="Waiting">The tasks with a passed gate and a local draft that was not published.</param>
/// <param name="BaseBranch">The branch pull requests go to.</param>
public sealed record DraftsView(string Publisher, bool Pushes, string? Warning, IReadOnlyList<string> Waiting, string BaseBranch);

/// <summary>What "Publish waiting drafts" did.</summary>
public sealed record DraftsPublished(int Published, int Failed, int Skipped, IReadOnlyList<string> Messages, string Summary);

/// <summary>The waiting local drafts: shown on the Pool and Settings pages, published by a button after a confirm (task 1134, ADR 0223).</summary>
public sealed class DraftOperations(GhProcessRun? run = null)
{
    private DraftPublishService Service(ProjectScope scope, AutopilotConfig config)
    {
        var root = scope.Project.RepositoryFolder;
        var process = run ?? ProcessRunner.RunAsync;
        if (scope.Options.DraftPublishers is { } factory)
        {
            return factory(root, config, scope.DataFolder, scope.LocalTasks, process);
        }

        IPublisher remote = GitHubPublisher.IsSelected(config.Modules.Publisher)
            ? new GitHubPublisher(root, config.Remote, config.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config), config.Publisher.Draft,
                id => scope.LocalTasks is not null && Autopilot.Core.Tasks.LocalTaskService.TryParseNumber(id, out var number) ? scope.LocalTasks.Get(number)?.ExternalId : null, process)
            : new LocalPublisher(root, scope.DataFolder);
        var items = scope.LocalTasks is { } tasks
            ? (IWorkItemSource)new Autopilot.Core.Tasks.LocalTaskWorkItemSource(tasks, new TriageStore(root, scope.DataFolder))
            : new LocalWorkItemSource(root, scope.DataFolder);
        return new DraftPublishService(root, scope.DataFolder, config, remote, items, process);
    }

    public async Task<DraftsView> StatusAsync(ProjectScope scope, CancellationToken ct)
    {
        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var local = LocalDraftAdvice.IsLocal(config.Modules.Publisher);
        string? warning = null;
        if (local && LocalDraftAdvice.IntakePromisesPullRequests(config))
        {
            var kind = await LocalDraftAdvice.RemoteKindAsync(scope.Project.RepositoryFolder, config.Remote, run ?? ProcessRunner.RunAsync, ct).ConfigureAwait(false);
            warning = LocalDraftAdvice.Warning(config, kind);
        }

        var waiting = await Service(scope, config).WaitingAsync(ct).ConfigureAwait(false);
        return new DraftsView(string.IsNullOrWhiteSpace(config.Modules.Publisher.Type) ? "local" : config.Modules.Publisher.Type, !local, warning, waiting, config.BaseBranch);
    }

    public async Task<DraftsPublished> PublishWaitingAsync(ProjectScope scope, CancellationToken ct)
    {
        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var outcomes = await Service(scope, config).PublishWaitingAsync(ct).ConfigureAwait(false);
        return new DraftsPublished(
            outcomes.Count(o => o.Status == DraftPublishStatus.Published),
            outcomes.Count(o => o.Status == DraftPublishStatus.Failed),
            outcomes.Count(o => o.Status is DraftPublishStatus.Refused or DraftPublishStatus.AlreadyPublished),
            [.. outcomes.Select(o => o.Message)],
            DraftPublishService.Summary(outcomes));
    }
}
