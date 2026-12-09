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
        }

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
            }
        }

        return summary is null && testing is null && files is null ? null : new ReleasedDetails(summary, testing, files);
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
