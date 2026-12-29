using System.Text.Json;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

/// <summary>
/// ADR 0317. The test files the red-test step created, each with the mode and the content id (git blob) it had in that
/// step's commit. The record lives in the run folder, so only the pipeline says which commit that was: a commit message or a
/// file in the worktree says nothing. <c>scope.task-paths</c> does not count a file of the record that is the same at the judged
/// head and new against the judged base. Whenever the record is missing or cannot be read, it counts every file.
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

    /// <summary><see cref="UnchangedAsync"/> as the evidence of the gate holds it: null when there is no file.</summary>
    public static async Task<IReadOnlyList<string>?> ForGateAsync(GitClient git, string runFolder, string head, CancellationToken ct) =>
        await UnchangedAsync(git, runFolder, head, ct).ConfigureAwait(false) is { Count: > 0 } files ? files : null;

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
