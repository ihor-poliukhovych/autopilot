using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;

namespace Autopilot.Core.PullRequests;

/// <summary>How publishing one waiting local draft ended.</summary>
public enum DraftPublishStatus
{
    /// <summary>The branch was pushed and the pull request opened (or updated).</summary>
    Published,

    /// <summary>An earlier publish already did it; nothing changed.</summary>
    AlreadyPublished,

    /// <summary>The task has no passed gate or no local draft, or the publisher is local. Nothing changed.</summary>
    Refused,

    /// <summary>The publisher failed; the message says why.</summary>
    Failed,
}

public sealed record DraftPublishOutcome(string Id, DraftPublishStatus Status, string Message, string? Url = null);

/// <summary>
/// Publishes the existing local drafts of passed tasks with the publisher the owner chose (task 1134, ADR 0223): pushes the branch and
/// opens one pull request. The title follows the repository's title rule (the pattern of <c>.github/workflows/pr-title.yml</c>);
/// the body is the stored <c>PULL_REQUEST.md</c>. A <c>published.json</c> in the run folder makes a second call change nothing.
/// </summary>
public sealed class DraftPublishService(string projectRoot, string? dataFolder, AutopilotConfig config, IPublisher remote, IWorkItemSource items, GhProcessRun run)
{
    /// <summary>The file in the run folder that records a published draft.</summary>
    public const string MarkerFile = "published.json";

    /// <summary>The repository's pull request title rule (conventional type, at most 72 characters after the type).</summary>
    public static readonly Regex TitleRule = new(@"^(#[0-9]+ )?(feat|fix|docs|refactor|test|perf|build|ci|chore)(\([a-z0-9-]+\))?!?: [a-z0-9].{0,71}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The title of the pull request: the configured one when it passes the rule, else a conventional one cut at a word.</summary>
    public static string Title(AutopilotConfig config, WorkItem item)
    {
        var configured = NamingTemplates.PullRequestTitleOverride(config, item);
        if (configured is not null && !configured.Contains('\n', StringComparison.Ordinal) && TitleRule.IsMatch(configured))
        {
            return configured;
        }

        return CommitMessages.PullRequestTitle(CommitStyles.Conventional, item) ?? "chore: update";
    }

    /// <summary>Records a published draft in its run folder. Never throws for a folder problem: the pull request exists either way.</summary>
    public static void WriteMarker(string runFolder, string branch, string location)
    {
        try
        {
            Directory.CreateDirectory(runFolder);
            File.WriteAllText(Path.Combine(runFolder, MarkerFile),
                JsonSerializer.Serialize(new { branch, url = location, at = DateTimeOffset.UtcNow }, ConfigLoader.JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The pull request exists; a repeat updates it instead of opening a second one.
        }
    }

    /// <summary>Called with the task id, the branch and the pull request address after a draft was published (the task history line).</summary>
    public Action<string, string, string>? OnPublished { get; init; }

    private string RunFolderOf(string id) => ProjectPaths.RunFolder(projectRoot, id, dataFolder);

    /// <summary>The local branch of the task, or null when there is none.</summary>
    private async Task<string?> LocalBranchAsync(string id, CancellationToken ct)
    {
        foreach (var name in NamingTemplates.TaskBranchNames(config, id))
        {
            var found = await run("git", ["rev-parse", "--verify", "--quiet", "refs/heads/" + name], projectRoot, TimeSpan.FromSeconds(30),
                new Dictionary<string, string?> { ["LC_ALL"] = "C" }, ct).ConfigureAwait(false);
            if (found.Succeeded)
            {
                return name;
            }
        }

        return null;
    }

    private static bool IsPublished(string runFolder) => File.Exists(Path.Combine(runFolder, MarkerFile));

    /// <summary>The ids of the tasks whose gate passed, that have a local draft and were not published yet.</summary>
    public async Task<IReadOnlyList<string>> WaitingAsync(CancellationToken ct)
    {
        var runs = Path.Combine(ProjectPaths.OutFolder(projectRoot, dataFolder), "runs");
        if (!Directory.Exists(runs))
        {
            return [];
        }

        var waiting = new List<string>();
        foreach (var id in Directory.GetDirectories(runs).Select(Path.GetFileName).OfType<string>().Where(ProjectPaths.IsValidId).OrderBy(i => i, StringComparer.Ordinal))
        {
            var folder = RunFolderOf(id);
            if (IsPublished(folder) || !File.Exists(Path.Combine(folder, "PULL_REQUEST.md")) || !GateReport.ReadPassedAndApproved(folder))
            {
                continue;
            }

            if (await items.GetAsync(id, ct).ConfigureAwait(false) is not { } item || item.Finished
                || string.Equals(item.State, "closed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await LocalBranchAsync(id, ct).ConfigureAwait(false) is not null)
            {
                waiting.Add(id);
            }
        }

        return waiting;
    }

    /// <summary>Publishes the local draft of one task.</summary>
    public async Task<DraftPublishOutcome> PublishAsync(string id, CancellationToken ct)
    {
        if (LocalDraftAdvice.IsLocal(config.Modules.Publisher))
        {
            return new DraftPublishOutcome(id, DraftPublishStatus.Refused,
                "The publisher is \"local\", so nothing can be published. Choose the GitHub or Azure DevOps publisher in Settings first (modules.publisher.type).");
        }

        if (!ProjectPaths.IsValidId(id))
        {
            return new DraftPublishOutcome(id, DraftPublishStatus.Refused, ProjectPaths.InvalidIdMessage(id));
        }

        var folder = RunFolderOf(id);
        if (IsPublished(folder))
        {
            string? url = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, MarkerFile)));
                url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // The marker only needs to exist.
            }

            return new DraftPublishOutcome(id, DraftPublishStatus.AlreadyPublished, $"Task {id} is already published{(url is null ? string.Empty : ": " + url)}. Nothing changed.", url);
        }

        var bodyFile = Path.Combine(folder, "PULL_REQUEST.md");
        if (!File.Exists(bodyFile) || !GateReport.ReadPassedAndApproved(folder))
        {
            return new DraftPublishOutcome(id, DraftPublishStatus.Refused, $"Task {id} has no passed gate with a draft in {folder}, so there is nothing to publish.");
        }

        var item = await items.GetAsync(id, ct).ConfigureAwait(false);
        if (item is null)
        {
            return new DraftPublishOutcome(id, DraftPublishStatus.Refused, $"There is no task {id}.");
        }

        if (await LocalBranchAsync(id, ct).ConfigureAwait(false) is not { } branch)
        {
            return new DraftPublishOutcome(id, DraftPublishStatus.Refused, $"Task {id} has no local branch ({NamingTemplates.TaskBranch(config, id)}), so there is no draft to publish.");
        }

        var body = await File.ReadAllTextAsync(bodyFile, ct).ConfigureAwait(false);
        var request = new PublishRequest(item, branch, string.Empty, new GateDecision(GateOutcome.Passed, []), new Evidence(item.Id, null, null, null),
            Title: Title(config, item));
        PublishResult result;
        GitHubPublisher.BodyOverride.Value = body;
        try
        {
            result = await remote.PublishAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            GitHubPublisher.BodyOverride.Value = null;
        }

        if (!result.Succeeded)
        {
            return new DraftPublishOutcome(id, DraftPublishStatus.Failed, $"Publishing task {id} failed: {result.Error}");
        }

        WriteMarker(folder, result.BranchName ?? branch, result.Location);
        OnPublished?.Invoke(id, result.BranchName ?? branch, result.Location);
        return new DraftPublishOutcome(id, DraftPublishStatus.Published, $"Published task {id}: {result.Location}", result.Location);
    }

    /// <summary>Publishes every waiting draft, one after the other.</summary>
    public async Task<IReadOnlyList<DraftPublishOutcome>> PublishWaitingAsync(CancellationToken ct)
    {
        var outcomes = new List<DraftPublishOutcome>();
        foreach (var id in await WaitingAsync(ct).ConfigureAwait(false))
        {
            outcomes.Add(await PublishAsync(id, ct).ConfigureAwait(false));
        }

        return outcomes;
    }

    /// <summary>One line for a list of outcomes.</summary>
    public static string Summary(IReadOnlyList<DraftPublishOutcome> outcomes) =>
        outcomes.Count == 0
            ? "No drafts are waiting."
            : string.Create(CultureInfo.InvariantCulture, $"{outcomes.Count(o => o.Status == DraftPublishStatus.Published)} published, {outcomes.Count(o => o.Status == DraftPublishStatus.Failed)} failed, {outcomes.Count(o => o.Status is DraftPublishStatus.Refused or DraftPublishStatus.AlreadyPublished)} left as they were.");
}
