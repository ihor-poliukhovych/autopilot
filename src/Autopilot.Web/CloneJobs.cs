using System.Collections.Concurrent;
using Autopilot.Core.Git;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>What the wizard shows about a clone: running (with the seconds and the size so far), done or failed (git's message).</summary>
public sealed record CloneView(string Id, string State, string Target, int Seconds, long Bytes, string Output, string? Problem);

/// <summary>
/// The clones started from step 1 of the add-project wizard (task 645). A clone runs in the background and the page asks
/// for its state; git has no output stream here, so while it runs the page shows the time and the size of the folder.
/// </summary>
public sealed class CloneJobs(WebUiOptions options)
{
    private sealed class Job(string target, string url, DateTimeOffset started)
    {
        public string Target { get; } = target;
        public string Url { get; } = url;
        public DateTimeOffset Started { get; } = started;
        public CloneResult? Result { get; set; }
    }

    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    /// <summary>The parent folder offered first: the folder that holds the newest project's repository, else a "code" folder of the user.</summary>
    public string ProposedParent()
    {
        try
        {
            foreach (var project in new ProjectRegistry(options.Workspace).List().OrderByDescending(p => p.CreatedAt))
            {
                if (Path.GetDirectoryName(project.RepositoryFolder.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } parent && Directory.Exists(parent))
                {
                    return parent;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceException)
        {
            // Fall through to the user's own folder.
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "code");
    }

    /// <summary>Checks the URL and the target, then starts the clone. A problem (bad URL, target not empty) is an ArgumentException.</summary>
    public CloneView Start(string? url, string? parent)
    {
        var (target, problem) = RepositoryCloner.Plan(url, parent);
        if (problem is not null || target is null)
        {
            throw new ArgumentException(problem);
        }

        if (_jobs.Values.Any(j => j.Result is null && string.Equals(j.Target, target, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ConflictException($"A clone into {target} is already running.");
        }

        var id = Guid.NewGuid().ToString("N");
        var job = new Job(target, url!.Trim(), options.Clock.GetUtcNow());
        _jobs[id] = job;
        // The clone is not tied to the request: leaving the page does not kill it, the folder is then simply there.
        _ = Task.Run(async () =>
        {
            try
            {
                job.Result = await RepositoryCloner.CloneAsync(job.Url, parent!, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                job.Result = new CloneResult(false, job.Target, string.Empty, ex.Message);
            }
        });
        return View(id, job);
    }

    public CloneView? Get(string id) => _jobs.TryGetValue(id, out var job) ? View(id, job) : null;

    private CloneView View(string id, Job job)
    {
        var seconds = (int)(options.Clock.GetUtcNow() - job.Started).TotalSeconds;
        var result = job.Result;
        return new CloneView(id, result is null ? "running" : result.Succeeded ? "done" : "failed", job.Target, seconds,
            result is null ? SizeOf(job.Target) : 0, result?.Output ?? string.Empty, result?.Problem);
    }

    private static long SizeOf(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
