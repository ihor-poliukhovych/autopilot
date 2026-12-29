using System.Text.Json;
using Autopilot.Core.Git;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tasks;

/// <summary>
/// Reads what the final comment needs about a released task (ADR 0138): the implementer's summary and the tests that prove it from the
/// task's last published run (<c>evidence.json</c>), and the files of the released commit. Every part is optional; a part that cannot be
/// read is left out and nothing throws.
/// </summary>
public static class ReleasedDetailsReader
{
    /// <summary>The function a <see cref="MergedTaskCloser"/> takes to fill the <c>released</c> event: it finds the task's work item id and reads its details.</summary>
    public static Func<ReleasedTask, CancellationToken, Task<ReleasedDetails?>> Resolver(LocalTaskService tasks, string projectRoot, string? dataFolder, GitClient? git)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return (task, ct) => tasks.Get(task.Number) is { } found
            ? ReadAsync(projectRoot, dataFolder, found.Id, task, git, ct)
            : Task.FromResult<ReleasedDetails?>(null);
    }

    public static async Task<ReleasedDetails?> ReadAsync(string projectRoot, string? dataFolder, string workItemId, ReleasedTask task, GitClient? git, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        string? summary = null;
        IReadOnlyList<string>? testing = null;
        try
        {
            var file = Path.Combine(ProjectPaths.RunFolder(projectRoot, workItemId, dataFolder), "evidence.json");
            if (File.Exists(file))
            {
                (summary, testing) = ParseEvidence(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            // The evidence file is optional detail; without it the details are simply left out.
        }

        var (remaining, stopReason, notRun) = await ReadUnfinishedReviewAsync(ProjectPaths.RunFolder(projectRoot, workItemId, dataFolder), ct).ConfigureAwait(false);
        IReadOnlyList<string>? files = null;
        if (git is not null && task.PullRequestUrl is not null && task.Sha.Length > 0)
        {
            // Only a commit that carries the whole pull request (a squash or merge commit) is read: the files of a branch tip would be one commit's.
            try
            {
                files = (await git.GetChangesAsync(task.Sha + "^", task.Sha, ct).ConfigureAwait(false)).Select(c => c.Path).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The file list is optional detail; a commit git cannot diff just has no list.
            }
        }

        return summary is null && testing is null && files is null && remaining is null && !notRun ? null : new ReleasedDetails(summary, testing, files, remaining, stopReason, notRun);
    }

    /// <summary>
    /// The review findings still open when the last review round did not approve (ADR 0029 keeps the verdict the model's own, so a
    /// stop on a cap, a timeout or an unavailable reviewer ends with request-changes), and the reason the loop stopped.
    /// Both null when the last round approved or there is no review history.
    /// </summary>
    public static async Task<(IReadOnlyList<string>? Remaining, string? StopReason, bool NotRun)> ReadUnfinishedReviewAsync(string runFolder, CancellationToken ct)
    {
        try
        {
            var records = await Review.ReviewRoundHistory.ReadAsync(runFolder, ct).ConfigureAwait(false);
            if (records.Count == 0)
            {
                return await ReadNotRunAsync(runFolder, ct).ConfigureAwait(false);
            }

            if (records[^1].Verdict == "approve")
            {
                return (null, null, false);
            }

            var open = Review.ReviewRoundHistory.OpenFindings(records).Select(f => f.Text).Distinct(StringComparer.Ordinal).ToList();
            return (open.Count > 0 ? open : null, records[^1].StopReason, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, null, false);
        }
    }

    // No review round was recorded. When the run's REJECTED.md says the reviewer gave no verdict, the review never ran; its reason is the
    // line under the heading (for example the agent error or the timeout).
    private static async Task<(IReadOnlyList<string>?, string?, bool)> ReadNotRunAsync(string runFolder, CancellationToken ct)
    {
        var file = Path.Combine(runFolder, "REJECTED.md");
        if (!File.Exists(file))
        {
            return (null, null, false);
        }

        var lines = (await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Split(['\r', '\n']);
        if (!lines.Any(l => l.Contains($"[{Gate.MergeGate.ReviewRule}] No reviewer verdict", StringComparison.Ordinal)))
        {
            return (null, null, false);
        }

        var reason = lines.Skip(1).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        return (null, reason, true);
    }

    /// <summary>The self-review's summary and tests that prove it from the text of <c>evidence.json</c>; null for what is missing.</summary>
    public static (string? Summary, IReadOnlyList<string>? Testing) ParseEvidence(string evidenceJson)
    {
        using var document = JsonDocument.Parse(evidenceJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object || Find(document.RootElement, "selfReview") is not { ValueKind: JsonValueKind.Object } review)
        {
            return (null, null);
        }

        var summary = Find(review, "summary") is { ValueKind: JsonValueKind.String } s && !string.IsNullOrWhiteSpace(s.GetString()) ? s.GetString()!.Trim() : null;
        var testing = Find(review, "testsThatProveIt") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!.Trim()).Where(t => t.Length > 0).ToList()
            : null;
        return (summary, testing is { Count: > 0 } ? testing : null);
    }

    private static JsonElement? Find(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }
}
