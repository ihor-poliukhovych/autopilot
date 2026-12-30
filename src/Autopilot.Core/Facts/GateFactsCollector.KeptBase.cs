using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;

namespace Autopilot.Core.Facts;

// ADR 0329: the worktree of a fresh gate-base run is kept for gate-basetests, but only while it can give the answer a new worktree gives.
public sealed partial class GateFactsCollector
{
    /// <summary>Most ignored files recorded after the base build; more than this means the record costs more than a new worktree saves.</summary>
    private const int MaxRecordedFiles = 100_000;

    /// <summary>Most bytes of ignored files hashed for the record.</summary>
    private const long MaxRecordedBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>What a base run keeps: its worktree and the ignored files the configured build left in it.</summary>
    internal sealed class BaseKeep
    {
        /// <summary>The ignored files after the build and before the tests (path to size and hash); null when none could be recorded.</summary>
        public IReadOnlyDictionary<string, string>? Ignored { get; set; }

        /// <summary>Set when the run ended and left its worktree in place.</summary>
        public string? Path { get; set; }

        public string? Commit { get; set; }
    }

    internal readonly ConcurrentDictionary<string, BaseKeep> keptBases = new(StringComparer.Ordinal);

    public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
    {
        try
        {
            return await CollectCoreAsync(workItemId, baseCommit, headCommit, evidence, ct).ConfigureAwait(false);
        }
        finally
        {
            // A base worktree kept for gate-basetests that was not used (a timeout, a stop, no new test class) is removed here.
            await DiscardKeptBaseAsync(workItemId, null).ConfigureAwait(false);
        }
    }

    private async Task RecordIgnoredFilesAsync(BaseKeep keep, string path, string label, StringBuilder log, CancellationToken ct)
    {
        keep.Ignored = await IgnoredFilesAsync(path, ct).ConfigureAwait(false);
        if (keep.Ignored is null)
        {
            log.AppendLine($"== {label}: the worktree is not kept for the new tests: its ignored files could not be recorded cheaply");
        }
    }

    /// <summary>
    /// The kept base worktree when it may be reused (Reused is true), else a new worktree at the base commit at <paramref name="path"/>.
    /// </summary>
    private async Task<(string Path, bool Reused)> KeptOrNewBaseWorktreeAsync(string workItemId, string baseCommit, string path, StringBuilder log, CancellationToken ct)
    {
        if (await TryReuseKeptBaseAsync(workItemId, baseCommit, log, ct).ConfigureAwait(false) is { } kept)
        {
            return (kept, true);
        }

        await NewBaseWorktreeAsync(baseCommit, path, ct).ConfigureAwait(false);
        return (path, false);
    }

    /// <summary>The build failed in the reused worktree: it is dropped and a new gate-basetests worktree is made; only a repeat there counts.</summary>
    private async Task<string> ReplaceReusedWorktreeAsync(string workItemId, string baseCommit, string reusedPath, StringBuilder log, CancellationToken ct)
    {
        log.AppendLine("== gate-basetests: the build failed in the reused worktree of gate-base, so setup, build and tests are repeated in a new worktree and only that result counts");
        await RemoveKeptWorktreeAsync(reusedPath, log).ConfigureAwait(false);
        var path = System.IO.Path.Combine(worktreeRoot, InternalName(workItemId, "gate-basetests"));
        await NewBaseWorktreeAsync(baseCommit, path, ct).ConfigureAwait(false);
        return path;
    }

    /// <summary>A new worktree at the base commit at <paramref name="path"/>; a folder that is already there is removed first.</summary>
    private async Task NewBaseWorktreeAsync(string baseCommit, string path, CancellationToken ct)
    {
        if (Directory.Exists(path))
        {
            await git.RemoveWorktreeAsync(path, ct).ConfigureAwait(false);
        }

        await git.AddDetachedWorktreeAsync(path, baseCommit, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the worktree a base run kept for this work item, if any. It never throws.</summary>
    private async Task DiscardKeptBaseAsync(string workItemId, StringBuilder? log)
    {
        if (!keptBases.TryRemove(workItemId, out var kept) || kept.Path is null)
        {
            return;
        }

        await RemoveKeptWorktreeAsync(kept.Path, log).ConfigureAwait(false);
    }

    private async Task RemoveKeptWorktreeAsync(string path, StringBuilder? log)
    {
        try
        {
            await git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.AppendLine($"== gate-basetests: the kept base worktree could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// The worktree the base run kept, put back to the base commit, when reusing it must give the answer a new worktree gives:
    /// it is at the same commit, git resets it with no change left over in tracked or untracked files, and its ignored files (what a
    /// reset and a clean leave alone, such as <c>bin</c> and <c>obj</c>) are exactly those recorded after the base build. Otherwise the
    /// kept worktree is removed, the reason is logged, and null means a new worktree is made. A stop during the comparison removes the
    /// folder too, because the entry is already taken out of the list.
    /// </summary>
    internal async Task<string?> TryReuseKeptBaseAsync(string workItemId, string baseCommit, StringBuilder log, CancellationToken ct)
    {
        if (!keptBases.TryRemove(workItemId, out var kept) || kept.Path is null)
        {
            return null;
        }

        string? reason;
        try
        {
            reason = kept.Ignored is null ? "the ignored files of the base worktree were not recorded" : await WhyNotReusableAsync(kept, baseCommit, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RemoveKeptWorktreeAsync(kept.Path, null).ConfigureAwait(false);
            throw;
        }

        if (reason is null)
        {
            log.AppendLine($"== gate-basetests ({CommitId.Short(baseCommit, 12)}): reusing the worktree of gate-base, reset to the base commit; its {kept.Ignored!.Count} ignored file(s) are as the base build left them");
            return kept.Path;
        }

        log.AppendLine($"== gate-basetests: a new worktree is made, because {reason}");
        await RemoveKeptWorktreeAsync(kept.Path, log).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> WhyNotReusableAsync(BaseKeep kept, string baseCommit, CancellationToken ct)
    {
        var path = kept.Path!;
        if (!string.Equals(kept.Commit, baseCommit, StringComparison.Ordinal))
        {
            return "the kept worktree is at another commit";
        }

        if (!Directory.Exists(path))
        {
            return "the kept worktree is gone";
        }

        try
        {
            await git.ResetHardAsync(path, baseCommit, ct).ConfigureAwait(false);
            var clean = await GitClient.RunAsync(path, ["clean", "-ffd"], ct).ConfigureAwait(false);
            if (!clean.Succeeded)
            {
                return "git clean failed in the kept worktree";
            }

            var status = await GitClient.RunAsync(path, ["status", "--porcelain"], ct).ConfigureAwait(false);
            if (!status.Succeeded || !string.IsNullOrWhiteSpace(status.StandardOutput))
            {
                return "the kept worktree still differs from the base commit after the reset";
            }

            var now = await IgnoredFilesAsync(path, ct).ConfigureAwait(false);
            if (now is null)
            {
                return "the ignored files of the kept worktree could not be read";
            }

            return DescribeIgnoredChange(kept.Ignored!, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"the kept worktree could not be reset: {ex.Message}";
        }
    }

    /// <summary>Null when both records are equal; else a sentence naming the first files that were added, changed or removed.</summary>
    internal static string? DescribeIgnoredChange(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> now)
    {
        var changes = new List<string>();
        changes.AddRange(now.Keys.Where(k => !before.ContainsKey(k)).Order(StringComparer.Ordinal).Select(k => "added " + k));
        changes.AddRange(before.Where(kv => now.TryGetValue(kv.Key, out var v) && v != kv.Value).Select(kv => kv.Key).Order(StringComparer.Ordinal).Select(k => "changed " + k));
        changes.AddRange(before.Keys.Where(k => !now.ContainsKey(k)).Order(StringComparer.Ordinal).Select(k => "removed " + k));
        if (changes.Count == 0)
        {
            return null;
        }

        var shown = string.Join(", ", changes.Take(5));
        return $"the base test run changed the ignored files ({changes.Count}): {shown}{(changes.Count > 5 ? ", ..." : "")}";
    }

    /// <summary>
    /// Path, size and content hash of every ignored file in a checkout (what <c>git clean -ffd</c> and <c>git reset --hard</c> leave alone).
    /// Folders without a file are not seen: git lists files only. Null when git cannot list them, a file cannot be read, or there are
    /// more than the record is worth.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, string>?> IgnoredFilesAsync(string path, CancellationToken ct)
    {
        var list = await GitClient.RunAsync(path, ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"], ct).ConfigureAwait(false);
        if (!list.Succeeded)
        {
            return null;
        }

        var record = new Dictionary<string, string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var relative in list.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Count >= MaxRecordedFiles)
            {
                return null;
            }

            var full = System.IO.Path.Combine(path, relative);
            try
            {
                var info = new FileInfo(full);
                if (info.LinkTarget is { } target)
                {
                    record[relative] = "link " + target;
                    continue;
                }

                if (!info.Exists)
                {
                    record[relative] = "missing";
                    continue;
                }

                bytes += info.Length;
                if (bytes > MaxRecordedBytes)
                {
                    return null;
                }

                await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                record[relative] = $"{info.Length} {Convert.ToHexStringLower(hash)}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return record;
    }
}
