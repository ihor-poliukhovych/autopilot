using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>What one intake run did. <see cref="Error"/> is set when the issues could not be read; nothing was changed then.</summary>
public sealed record GitHubIntakeReport(IReadOnlyList<int> CreatedTasks, int AlreadyImported, int Skipped, string? Error, IReadOnlyList<int>? SkippedNoLabel = null)
{
    public bool Succeeded => Error is null;

    /// <summary>One sentence for the Settings page and the CLI.</summary>
    public string Summary
    {
        get
        {
            if (Error is not null)
            {
                return "Could not check: " + Error;
            }

            var created = CreatedTasks.Count == 0
                ? "No new issues."
                : $"{CreatedTasks.Count} new {(CreatedTasks.Count == 1 ? "issue" : "issues")} became {(CreatedTasks.Count == 1 ? "a task" : "tasks")} {string.Join(", ", CreatedTasks.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))}.";
            var line = $"{created} {AlreadyImported} already imported.";
            return SkippedNoLabel is { Count: > 0 } ? line + " " + NoLabelSentence(SkippedNoLabel) : line;
        }
    }

    /// <summary>The open issues the intake never imports for having none of the configured labels, with the fix.</summary>
    public static string NoLabelSentence(IReadOnlyList<int> numbers) =>
        $"{numbers.Count} open {(numbers.Count == 1 ? "issue" : "issues")} skipped: no configured label ({string.Join(", ", numbers.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))}). Add a label, or add it to intake.github.labels.";
}

/// <summary>
/// Turns the open issues of a GitHub repository into local tasks in the Inbox, reusing <see cref="LocalTaskService.Import"/>
/// (the path of the tracker import). The task's external id is <c>github:owner/repo#N</c>, so a repeat run creates
/// nothing and a task a person changed is never overwritten. Issue text is untrusted data: see <see cref="IssueText"/>.
/// The intake writes nothing to GitHub, and no task joins the pool by itself.
/// </summary>
public sealed class GitHubIntakeService(LocalTaskService tasks, IGitHubIssueReader reader, TimeProvider? clock = null)
{
    public const string FromGithubLabel = "from-github";
    public const string BugLabel = "bug";
    public const string IdeaLabel = "idea";

    public static string ExternalIdPrefix(string repository) => $"github:{repository.Trim().ToLowerInvariant()}#";

    public static string ExternalId(string repository, int number) => ExternalIdPrefix(repository) + number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads once and imports what is new. A read error is returned in the report, not thrown.</summary>
    public async Task<GitHubIntakeReport> RunAsync(GithubIntakeConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        GitHubIntakeReport report;
        try
        {
            report = await ImportAsync(config, ct).ConfigureAwait(false);
        }
        catch (IntakeReadException ex)
        {
            report = new GitHubIntakeReport([], 0, 0, ex.Message);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            report = new GitHubIntakeReport([], 0, 0, "GitHub gave an answer that could not be read (" + ex.GetType().Name + ").");
        }

        tasks.MarkIntake(now, report.Summary);
        return report;
    }

    private async Task<GitHubIntakeReport> ImportAsync(GithubIntakeConfig config, CancellationToken ct)
    {
        var repository = config.Repository?.Trim();
        if (!GithubIntakeConfig.IsRepository(repository))
        {
            throw new IntakeReadException("intake.github.repository is not set to owner/name.");
        }

        var issues = await reader.ListOpenAsync(repository!, config.Labels, ct).ConfigureAwait(false);
        var created = new List<int>();
        int already = 0, skipped = 0;
        foreach (var issue in issues.OrderBy(i => i.Number))
        {
            if (issue.Number <= 0 || !config.Labels.Any(l => issue.Labels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }

            var externalId = ExternalId(repository!, issue.Number);
            var known = tasks.FindByExternalId(externalId);
            if (known is not null || tasks.FindByIssueLink(repository!, issue.Number) is not null)
            {
                // The label can arrive after the first import; adding it moves a waiting task to the front once.
                if (known is not null && CarriesUrgent(issue)
                    && !known.Labels.Contains(PoolService.UrgentLabel, StringComparer.OrdinalIgnoreCase))
                {
                    tasks.ChangeLabels(known.Number, [PoolService.UrgentLabel], null);
                }

                already++;
                continue;
            }

            var (task, outcome) = tasks.Import(ToImport(repository!, issue, externalId));
            if (outcome == ImportOutcome.Created)
            {
                created.Add(task.Number);
            }
            else
            {
                already++;
            }
        }

        return new GitHubIntakeReport(created, already, skipped, null, await UnlabelledAsync(repository!, config.Labels, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The open issues with none of the configured labels. Each new one is stored once, so its Inbox card shows once; nothing
    /// is imported here (ADR 0279). Best effort: a failed read only means no list.
    /// </summary>
    private async Task<IReadOnlyList<int>> UnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        IReadOnlyList<GitHubIssue> issues;
        try
        {
            issues = await reader.ListUnlabelledIssuesAsync(repository, labels, ct).ConfigureAwait(false);
        }
        catch (IntakeReadException)
        {
            return [];
        }

        var store = new SkippedIssueStore(tasks.Workspace, tasks.ProjectKey);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var waiting = new List<int>();
        foreach (var issue in issues.Where(i => i.Number > 0))
        {
            store.Record(repository, issue, now);
            // An issue a person ignored or imported by its card is not a skipped one any more.
            if (store.Get(repository, issue.Number)?.State == SkippedIssueStore.Shown)
            {
                waiting.Add(issue.Number);
            }
        }

        return waiting;
    }

    /// <summary>The task for an issue. Labels and the link are ours; only the title and the quoted text come from the issue.</summary>
    public static TaskImport ToImport(string repository, GitHubIssue issue, string externalId)
    {
        var name = $"{repository.Trim()}#{issue.Number.ToString(CultureInfo.InvariantCulture)}";
        var url = SafeUrl(issue.Url) ?? $"https://github.com/{repository.Trim()}/issues/{issue.Number.ToString(CultureInfo.InvariantCulture)}";
        var text = IssueText.Body(issue.Body);
        var source = ImportSourceLine.GitHubIssue(name, url);
        var body = text.Length == 0 ? source : source + "\n\n" + text;
        var isBug = issue.Labels.Contains("bug", StringComparer.OrdinalIgnoreCase);
        List<string> labels = [FromGithubLabel, isBug ? BugLabel : IdeaLabel];
        if (CarriesUrgent(issue))
        {
            labels.Add(PoolService.UrgentLabel);
        }

        return new TaskImport(externalId, IssueText.Title(issue.Title), body, labels, false, url);
    }

    /// <summary>ADR 0270: urgent is copied only from an issue the GitHub Actions bot opened; for every other author it is dropped.</summary>
    public static bool CarriesUrgent(GitHubIssue issue) =>
        issue.FromActionsBot && issue.Labels.Contains(PoolService.UrgentLabel, StringComparer.OrdinalIgnoreCase);

    /// <summary>The link only when it is a plain https link to github.com.</summary>
    private static string? SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.GetLeftPart(UriPartial.Path) : null;
}
