using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

/// <summary>
/// ADR 0317. The test files the red-test step created, each with the mode and the content id (git blob) it had in that
/// step's commit. The record lives in the run folder, so only the pipeline says which commit that was: a commit message or a
/// file in the worktree says nothing. <c>scope.task-paths</c> does not count a file of the record that is the same at the judged
/// head, new against the judged base and at a path the base branch has nothing at. Whenever the record is missing or cannot
/// be read, it counts every file.
/// </summary>
public static class RedTestFiles
{
    public const string FileName = "red-test-files.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One file as git stores it. <see cref="Path"/> is compared exactly, never normalised or without case.</summary>
    public sealed record Entry(string Path, string Mode, string Blob);

    /// <summary>The commit at the end of the red-test step and the files it vouches for.</summary>
    public sealed record Stored(string Commit, IReadOnlyList<Entry> Files);

    /// <summary>
    /// Records the test files that <paramref name="commit"/> has and <paramref name="stepStart"/> (the head before the step)
    /// has not, and keeps <paramref name="carried"/> (files of an earlier record that were still unchanged when the step
    /// started). A file that was there before, a rename, a link and a submodule are never added.
    /// </summary>
    public static async Task SaveAsync(
        GitClient git, string runFolder, string stepStart, string commit, IReadOnlyList<string> carried, IReadOnlyList<string> testPaths, CancellationToken ct)
    {
        var added = (await git.GetChangesAsync(stepStart, commit, ct).ConfigureAwait(false))
            .Where(c => c is { Kind: FileChangeKind.Added, OldPath: null, IsSymlink: false, IsSubmodule: false } && GlobMatcher.IsMatch(c.Path, testPaths))
            .Select(c => c.Path);
        var files = new List<Entry>();
        foreach (var path in added.Concat(carried).Distinct(StringComparer.Ordinal))
        {
            if (await ReadEntryAsync(git, commit, path, ct).ConfigureAwait(false) is { } entry)
            {
                files.Add(entry);
            }
        }

        await File.WriteAllTextAsync(System.IO.Path.Combine(runFolder, FileName), JsonSerializer.Serialize(new Stored(commit, files), Json), ct).ConfigureAwait(false);
    }

    /// <summary>The recorded files that are the same, in content and mode, at <paramref name="head"/>. Empty when unknown.</summary>
    public static async Task<IReadOnlyList<string>> UnchangedAsync(GitClient git, string runFolder, string head, CancellationToken ct)
    {
        try
        {
            var file = System.IO.Path.Combine(runFolder, FileName);
            if (!File.Exists(file)
                || JsonSerializer.Deserialize<Stored>(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false), Json) is not { Files: { } files })
            {
                return [];
            }

            var unchanged = new List<string>();
            foreach (var recorded in files)
            {
                if (recorded?.Path is { Length: > 0 } path && await ReadEntryAsync(git, head, path, ct).ConfigureAwait(false) == recorded)
                {
                    unchanged.Add(path);
                }
            }

            return unchanged;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or GitException)
        {
            // A record that cannot be read vouches for nothing: the gate reports the files as before.
            return [];
        }
    }

    /// <summary>
    /// The files of <see cref="UnchangedAsync"/> at whose path neither <paramref name="judgedBase"/> nor the current tip of the
    /// base branch has anything, as the evidence of the gate holds them: null when there is none, or the tip cannot be read.
    /// The tip is asked because the gate can judge an older base: when the merge before it is undone, another task's file at
    /// the path does not show in the judged change.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> ForGateAsync(
        GitClient git, AutopilotConfig config, string runFolder, string judgedBase, string head, CancellationToken ct)
    {
        var files = await UnchangedAsync(git, runFolder, head, ct).ConfigureAwait(false);
        if (files.Count == 0)
        {
            return null;
        }

        try
        {
            if (await git.ResolveBaseAsync(config.BaseBranch, config.Remote, ct).ConfigureAwait(false) is not { Branch: var tip })
            {
                return null;
            }

            // A local branch that diverged from the remote one resolves to the local commit: the remote one is asked too.
            var remote = await git.TryGetCommitAsync($"refs/remotes/{config.Remote}/{tip.Name}", ct).ConfigureAwait(false);
            IReadOnlyList<string> free = files;
            foreach (var commit in new[] { judgedBase, tip.Commit, remote }.OfType<string>().Distinct(StringComparer.Ordinal))
            {
                free = await NotTakenAsync(git, commit, free, ct).ConfigureAwait(false);
            }

            return free.Count > 0 ? free : null;
        }
        catch (GitException)
        {
            return null;
        }
    }

    // The paths at which the commit has no file, link, folder or submodule, and no file in place of one of their folders.
    // Case is ignored: on a file system without case the two spellings are one file.
    private static async Task<IReadOnlyList<string>> NotTakenAsync(GitClient git, string commit, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(git.RepositoryPath,
            ["--no-replace-objects", "ls-tree", "-r", "-t", "-z", "--full-tree", commit], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new GitException($"git ls-tree of {commit} failed: {result.Output.Trim()}");
        }

        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab < 0)
            {
                continue;
            }

            var path = line[(tab + 1)..];
            entries.Add(path);
            if (line[..tab].Split(' ') is not [_, "tree", _])
            {
                notFolders.Add(path);
            }
        }

        return [.. paths.Where(p => !entries.Contains(p) && !Folders(p).Any(notFolders.Contains))];
    }

    private static IEnumerable<string> Folders(string path)
    {
        for (var slash = path.IndexOf('/', StringComparison.Ordinal); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            yield return path[..slash];
        }
    }

    public static void Delete(string runFolder)
    {
        var file = System.IO.Path.Combine(runFolder, FileName);
        // File.Delete throws for a folder that is not there.
        if (File.Exists(file))
        {
            File.Delete(file);
        }
    }

    // The ordinary file at exactly this path in a commit; null for no file, a link, a folder or a submodule.
    // Replace refs are off: with one, an agent could make a commit answer with other content than it holds.
    private static async Task<Entry?> ReadEntryAsync(GitClient git, string commit, string path, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(git.RepositoryPath,
            ["--no-replace-objects", "--literal-pathspecs", "ls-tree", "-z", "--full-tree", commit, "--", path], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new GitException($"git ls-tree of {commit} failed: {result.Output.Trim()}");
        }

        foreach (var line in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            var fields = tab > 0 ? line[..tab].Split(' ') : [];
            if (fields is ["100644" or "100755", "blob", var blob] && string.Equals(line[(tab + 1)..], path, StringComparison.Ordinal))
            {
                return new Entry(path, fields[0], blob);
            }
        }

        return null;
    }
}
