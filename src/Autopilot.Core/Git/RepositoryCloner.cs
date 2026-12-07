using Autopilot.Core.Process;

namespace Autopilot.Core.Git;

/// <summary>The outcome of a clone: the folder when it worked, otherwise what went wrong in git's own words.</summary>
public sealed record CloneResult(bool Succeeded, string Folder, string Output, string? Problem);

/// <summary>
/// Clones a repository into a new folder for the add-project wizard (task 645). Uses the person's own git and
/// credentials; nothing is stored. The URL and the folder are separate arguments of the process, never a shell string.
/// </summary>
public static class RepositoryCloner
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(20);

    /// <summary>The folder a clone would get, or the reason it cannot be made. A target that exists must be an empty folder.</summary>
    public static (string? Target, string? Problem) Plan(string? url, string? parent, IReadOnlyList<string>? schemes = null)
    {
        if (GitUrl.Problem(url, schemes) is { } problem)
        {
            return (null, problem);
        }

        if (string.IsNullOrWhiteSpace(parent) || !Path.IsPathFullyQualified(parent.Trim()))
        {
            return (null, "Choose the parent folder: the full path of the folder the clone goes into.");
        }

        var target = Path.GetFullPath(Path.Combine(parent.Trim(), GitUrl.NameOf(url)!));
        if (File.Exists(target))
        {
            return (target, $"{target} is a file. Choose another parent folder.");
        }

        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            return (target, $"{target} is not empty. Choose another parent folder or an empty folder.");
        }

        return (target, null);
    }

    public static async Task<CloneResult> CloneAsync(string url, string parent, CancellationToken ct, IReadOnlyList<string>? schemes = null)
    {
        schemes ??= GitUrl.AllowedSchemes;
        var (target, problem) = Plan(url, parent, schemes);
        if (problem is not null || target is null)
        {
            return new CloneResult(false, target ?? string.Empty, string.Empty, problem);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var arguments = new List<string>
        {
            // Only these two protocols, also for what a server redirects to; "ext::" and "file" never run.
            "-c", "protocol.allow=never",
        };
        foreach (var scheme in schemes)
        {
            arguments.Add("-c");
            arguments.Add($"protocol.{scheme}.allow=always");
        }

        arguments.AddRange(["clone", "--progress", "--", url.Trim(), target]);
        var env = new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" };
        var result = await ProcessRunner.RunAsync("git", arguments, Path.GetDirectoryName(target)!, Timeout, env, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var message = result.TimedOut ? $"git clone did not finish in {Timeout.TotalMinutes:0} minutes." : LastLines(result.Output);
            return new CloneResult(false, target, result.Output, message);
        }

        return new CloneResult(true, target, result.Output, null);
    }

    /// <summary>The lines of git's output that say what failed (the "fatal:" and "error:" lines), else the last lines.</summary>
    public static string LastLines(string output)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var said = lines.Where(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal)).ToList();
        return string.Join(Environment.NewLine, said.Count > 0 ? said : lines.TakeLast(5));
    }
}
