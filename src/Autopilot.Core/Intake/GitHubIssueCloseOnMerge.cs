using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>
/// With <c>intake.github.closeOnMerge</c>, comments on the GitHub issue of a merged task and closes it (ADR 0089).
/// The comment is fixed text with the pull request link; nothing from the issue or the task goes into it.
/// A failure becomes one line in the task history and is never thrown.
/// </summary>
public sealed class GitHubIssueCloseOnMerge(LocalTaskService tasks, IGitHubIssueCloser closer)
{
    public const string HistoryKind = "github";

    private const string Prefix = "github:";

    public static string DoneText(int number) => $"GitHub issue #{number.ToString(CultureInfo.InvariantCulture)} commented and closed";

    /// <summary>Written when the comment is posted but the close failed, so a later run only closes.</summary>
    private static string CommentedText(int number) => $"GitHub issue #{number.ToString(CultureInfo.InvariantCulture)} commented, not closed";

    public async Task RunAsync(GithubIntakeConfig config, LocalTask task, string prLink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(task);
        if (!config.CloseOnMerge || !TryGetIssue(config, task.ExternalId, out var repository, out var number))
        {
            return;
        }

        var commented = false;
        try
        {
            var history = tasks.Show(task.Number)?.History;
            if (history is null || history.Any(h => h.Summary == DoneText(number)))
            {
                return;
            }

            if (await closer.IsClosedAsync(repository, number, ct).ConfigureAwait(false))
            {
                return;
            }

            commented = history.Any(h => h.Summary.StartsWith(CommentedText(number), StringComparison.Ordinal));
            if (!commented)
            {
                if (!IsLink(prLink))
                {
                    Log(task.Number, $"GitHub issue #{number} left open: there is no web link to the pull request");
                    return;
                }

                await closer.CommentAsync(repository, number, $"Done in {prLink}, merged to main.", ct).ConfigureAwait(false);
                commented = true;
            }

            await closer.CloseAsync(repository, number, ct).ConfigureAwait(false);
            Log(task.Number, DoneText(number));
        }
        catch (Exception ex)
        {
            var reason = ex is GitHubWriteException ? ex.Message : ex.GetType().Name;
            Log(task.Number, commented
                ? $"{CommentedText(number)}: {reason}"
                : $"GitHub issue #{number} left open: {reason}");
        }
    }

    private static bool TryGetIssue(GithubIntakeConfig config, string? externalId, out string repository, out int number)
    {
        repository = config.Repository?.Trim() ?? string.Empty;
        number = 0;
        if (!GithubIntakeConfig.IsRepository(repository) || externalId is null || !externalId.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var hash = externalId.LastIndexOf('#');
        return hash > Prefix.Length
            && externalId[Prefix.Length..hash].Equals(repository, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(externalId[(hash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out number)
            && number > 0;
    }

    /// <summary>A plain web address: no spaces and no user name or password in it.</summary>
    private static bool IsLink(string? link) =>
        link is not null && !link.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && Uri.TryCreate(link, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(uri.UserInfo);

    private void Log(int taskNumber, string line)
    {
        try
        {
            tasks.AppendHistory(taskNumber, HistoryKind, line);
        }
        catch (Exception)
        {
            // The history cannot be written (task gone, database busy); the caller still goes on.
        }
    }
}
