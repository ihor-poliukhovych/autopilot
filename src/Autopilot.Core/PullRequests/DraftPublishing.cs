using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.PullRequests;

/// <summary>How one publish-later call ended.</summary>
public enum DraftPublishStatus
{
    /// <summary>The branch was pushed and a pull request opened (or found).</summary>
    Published,

    /// <summary>The draft already has its pull request; nothing was changed.</summary>
    AlreadyPublished,

    /// <summary>There is nothing to publish, or the publisher cannot (local publisher, no passed gate, no local draft).</summary>
    Refused,

    /// <summary>The push or the pull request failed.</summary>
    Failed,
}

/// <summary>The result for one task.</summary>
public sealed record DraftPublishOutcome(string TaskId, DraftPublishStatus Status, string Message, string? Url = null);

/// <summary>
/// Publishes drafts the local publisher made before the owner chose a remote publisher (ADR 0229): pushes the task
/// branch and opens one pull request with the current publisher. A draft is local when its last run published, the gate passed,
/// and no pull request address is stored. Running it again changes nothing, because the address is stored on the run.
/// </summary>
public sealed class DraftPublishing(string projectRoot, string? dataFolder, AutopilotConfig config, RunStore runs, Workspace.Workspace workspace, string projectKey, LocalTaskService? tasks, GhProcessRun? run = null, IReadOnlySet<string>? integrated = null)
{
    /// <summary>Builds the client of the HTTP task source for the claim check. Null: the real network. A test gives a fake.</summary>
    public Func<HttpIntakeConfig, Intake.HttpTaskSourceClient>? SourceClients { get; init; }

    // Stores the pull request address on the run (the run row is the proof that a repeat changes nothing).
    private void StorePullRequest(long runId, string? address)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "UPDATE runs SET pull_request = $p WHERE project_key = $k AND id = $i", ("$p", address), ("$k", projectKey), ("$i", runId));
    }

    // A task merged into an integration branch travels in that branch's final pull request: it is not a waiting draft.
    private bool IsIntegrated(string taskId) => integrated?.Contains(taskId) == true;

    /// <summary>The longest pull request title.</summary>
    public const int MaxTitle = CommitMessages.MaxFirstLine;

    /// <summary>The drafts that wait: published locally, gate passed, no pull request, no decision of a person.</summary>
    public IReadOnlyList<RunRecord> Waiting() =>
        [.. runs.LastRuns().Values.Where(IsLocalDraft).Where(r => !IsClosed(r.WorkItemId) && !IsIntegrated(r.WorkItemId)).OrderBy(r => r.Id)];

    /// <summary>True for the last run of a task that left a local draft.</summary>
    public static bool IsLocalDraft(RunRecord r) =>
        string.Equals(r.Outcome, "published", StringComparison.OrdinalIgnoreCase)
        && string.Equals(r.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(r.PullRequest) && r.HumanDecision is null && !string.IsNullOrWhiteSpace(r.Branch);

    /// <summary>Publishes every waiting draft, one after the other.</summary>
    public async Task<IReadOnlyList<DraftPublishOutcome>> PublishAllAsync(CancellationToken ct)
    {
        var results = new List<DraftPublishOutcome>();
        if (Refusal() is { } refusal)
        {
            return [new DraftPublishOutcome(string.Empty, DraftPublishStatus.Refused, refusal)];
        }

        foreach (var draft in Waiting())
        {
            results.Add(await PublishAsync(draft.WorkItemId, ct).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>Publishes the local draft of one task. Refuses with a clear message instead of guessing.</summary>
    public async Task<DraftPublishOutcome> PublishAsync(string taskId, CancellationToken ct)
    {
        if (Refusal() is { } refusal)
        {
            return new DraftPublishOutcome(taskId, DraftPublishStatus.Refused, refusal);
        }

        var last = runs.List(taskId, 1).FirstOrDefault();
        if (last is null || !string.Equals(last.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase))
        {
            return Refused(taskId, $"Task {taskId} has no passed gate, so there is nothing to publish.");
        }

        if (!string.IsNullOrEmpty(last.PullRequest))
        {
            return new DraftPublishOutcome(taskId, DraftPublishStatus.AlreadyPublished, $"Task {taskId} already has its pull request: {last.PullRequest}. Nothing changed.", last.PullRequest);
        }

        var markdownPath = Path.Combine(ProjectPaths.RunFolder(projectRoot, taskId, dataFolder), "PULL_REQUEST.md");
        if (!IsLocalDraft(last) || !File.Exists(markdownPath))
        {
            return Refused(taskId, $"Task {taskId} has no local draft to publish (its last run did not leave a published draft with a branch).");
        }

        if (IsIntegrated(taskId))
        {
            return Refused(taskId, $"Task {taskId} is merged into the integration branch; its change goes out in the final pull request, so no separate pull request is opened.");
        }

        var item = ItemOf(taskId);
        if (item is null || IsClosed(taskId))
        {
            return Refused(taskId, $"Task {taskId} is closed or unknown, so its draft is not published.");
        }

        // ADR 0261: a task of the HTTP task source is published only while this machine holds its claim.
        if (tasks is not null && !await new Intake.SourceClaimGuard(tasks, SourceClients).ConfirmAsync(taskId, null, wait: false, ct).ConfigureAwait(false))
        {
            return Refused(taskId, $"Task {taskId}: its claim in the task source is lost or cannot be confirmed, so nothing is published.");
        }

        var github = new GitHubPublisher(projectRoot, config.Remote, config.BaseBranch, NamingTemplates.TaskBranchPrefix(config), config.Publisher.Draft,
            id => tasks is not null && LocalTaskService.TryParseNumber(id, out var n) ? tasks.Get(n)?.ExternalId : null, run,
            pushed: new Autopilot.Core.Pool.PushedHeadStore(workspace, projectKey));
        var markdown = await File.ReadAllTextAsync(markdownPath, ct).ConfigureAwait(false);
        var published = await github.PublishDraftAsync(item, last.Branch!, Title(config, item), markdown, ct).ConfigureAwait(false);
        if (!published.Succeeded && published.Refused)
        {
            // This path publishes the saved PULL_REQUEST.md, not a text built again: correcting the task would not change it.
            return Refused(taskId, $"Task {taskId}: {published.Error} The text that is published is the saved {markdownPath}: take the secret out of that file (and out of the task title, when it is there), then run publish again.");
        }

        if (!published.Succeeded)
        {
            return new DraftPublishOutcome(taskId, DraftPublishStatus.Failed, $"Task {taskId}: {published.Error}");
        }

        StorePullRequest(last.Id, published.Location);
        // This path does not write evidence.json again, so a later refused file would keep saying that the run was not published.
        AtResultReader.ClearRefused(ProjectPaths.RunFolder(projectRoot, taskId, dataFolder));
        return new DraftPublishOutcome(taskId, DraftPublishStatus.Published, $"Task {taskId}: published {published.Location}", published.Location);
    }

    /// <summary>The pull request title: the repository's title rule applied to the task, on one line, at most 72 characters, cut at a word.</summary>
    public static string Title(AutopilotConfig config, WorkItem item)
    {
        var title = NamingTemplates.PullRequestTitleOverride(config, item) ?? NamingTemplates.PullRequestTitle(config, item);
        var single = string.Join(' ', title.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        var fitted = CommitMessages.CutAtWord(single, MaxTitle);
        return fitted.Length == 0 ? "change" : fitted;
    }

    private string? Refusal()
    {
        var type = config.Modules.Publisher.Type;
        if (string.Equals(type, "local", StringComparison.OrdinalIgnoreCase))
        {
            return "The publisher is local, so there is nowhere to publish to. Choose the github publisher first (Settings, publisher card, or modules.publisher.type), then run publish again.";
        }

        return GitHubPublisher.IsSelected(config.Modules.Publisher)
            ? null
            : $"Publishing earlier drafts is built for the github publisher; the current publisher is \"{type}\".";
    }

    private static DraftPublishOutcome Refused(string taskId, string message) => new(taskId, DraftPublishStatus.Refused, message);

    private bool IsClosed(string taskId) =>
        tasks is not null && LocalTaskService.TryParseNumber(taskId, out var n) && tasks.Get(n)?.Closed == true;

    private WorkItem? ItemOf(string taskId)
    {
        if (tasks is null || !LocalTaskService.TryParseNumber(taskId, out var number) || tasks.Get(number) is not { } task)
        {
            return null;
        }

        return new WorkItem(task.Id, task.Title, task.Body, task.Labels, task.ExternalUrl, task.State);
    }
}
