using System.Text.RegularExpressions;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>A file served for a task's preview. <see cref="Content"/> is null when the file is over the size limit.</summary>
public sealed record RepoFile(byte[]? Content, string ContentType);

/// <summary>
/// A file of the project's repository that the saved description of a task links to (ADR 0342), read through git from
/// the task's newest run branches and then the base branch, never from a working folder. Only an <c>.html</c>, <c>.png</c>,
/// <c>.jpg</c>, <c>.gif</c> or <c>.webp</c> file at a relative path the description links to is served; everything
/// else is not found. The page is shown under <see cref="TaskMockups.Policy"/>.
/// </summary>
public static partial class TaskRepoFiles
{
    private const int RunBranchesToTry = 5;

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
    };

    [GeneratedRegex(@"(?<!!)\[[^\]\n]+\]\(([^)\s]+)\)")]
    private static partial Regex LinkPattern();

    /// <summary>The content type of an allowed path, or null for a path that is refused (absolute, dot segments, .git, other extension).</summary>
    public static string? ContentTypeOf(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 400 || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl))
        {
            return null;
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return Types.TryGetValue(Path.GetExtension(path), out var type) ? type : null;
    }

    /// <summary>True when the description has a Markdown link whose target is exactly <paramref name="path"/>.</summary>
    public static bool IsLinked(string? body, string path) =>
        !string.IsNullOrEmpty(body) && LinkPattern().Matches(body).Any(m => string.Equals(m.Groups[1].Value, path, StringComparison.Ordinal));

    /// <summary>The file, or null when the path is refused, the task does not link to it or no branch has it.</summary>
    public static async Task<RepoFile?> ReadAsync(ProjectScope scope, string id, string? path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (ContentTypeOf(path) is not { } type || !LocalTaskService.TryParseNumber(id, out var number))
        {
            return null;
        }

        var tasks = scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key);
        if (tasks.Get(number) is not { } task || !IsLinked(task.Body, path!))
        {
            return null;
        }

        var repo = scope.Project.RepositoryFolder;
        var git = new GitClient(repo);
        var branches = scope.Runs.List(id, RunBranchesToTry).Select(r => r.Branch).OfType<string>().ToList();
        branches.Add(scope.Settings.Read().Config.BaseBranch);
        foreach (var branch in branches.Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (await git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is not { } resolved ||
                    await git.TryReadBlobAtAsync(resolved.Commit, path!, TaskAttachments.MaxBytes, ct).ConfigureAwait(false) is not { } blob)
                {
                    continue;
                }

                return blob.IsSymbolicLink ? null : new RepoFile(blob.Content, type);
            }
            catch (GitException)
            {
                // Not on this branch (or the branch is gone): try the next one.
            }
        }

        return null;
    }
}
