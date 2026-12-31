using System.Collections.Concurrent;
using System.Globalization;

using Autopilot.Core.Git;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The ADR numbers that drafts published in this process hold, per repository, so two drafts of one pool run that
/// both took a number that is still free on the base branch do not publish it twice.
/// </summary>
public static class AdrNumberReservations
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> Held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Numbers (four digits) held by drafts other than <paramref name="owner"/>.</summary>
    public static IReadOnlySet<string> HeldByOthers(string repository, string owner) =>
        Held.TryGetValue(Key(repository), out var numbers)
            ? numbers.Where(n => !string.Equals(n.Value, owner, StringComparison.Ordinal)).Select(n => n.Key).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Records that the draft of <paramref name="owner"/> holds these numbers; its earlier ones are released.</summary>
    public static void Hold(string repository, string owner, IEnumerable<string> numbers)
    {
        var map = Held.GetOrAdd(Key(repository), _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        foreach (var old in map.Where(n => n.Value == owner).Select(n => n.Key).ToList())
        {
            map.TryRemove(old, out _);
        }

        foreach (var number in numbers)
        {
            map[number] = owner;
        }
    }

    private static string Key(string repository) => Path.GetFullPath(repository).TrimEnd('\\', '/');
}

public static partial class AdrNumberRepair
{
    /// <summary>
    /// Publish-time check: the records the branch added under <paramref name="adrPath"/> (not in the merge base
    /// with <paramref name="baseRevision"/>) whose number is taken on the base, or held by another draft of this pool
    /// run (<paramref name="reserved"/>), move to the next free number and are committed on their own as
    /// <c>docs(adr): renumber NNNN to MMMM</c>. File name, heading, index row and the references in the files the
    /// branch changed follow. A project without the folder, or a branch that added no record, changes nothing.
    /// Returns the numbers the branch's records hold afterwards, and the new commit: null when nothing moved, or when it
    /// is not exactly the renumbering on top of <paramref name="judgedHead"/> (a commit hook changed it, or the branch had moved).
    /// </summary>
    public static async Task<(IReadOnlyList<AdrRenumbering> Moved, IReadOnlyList<string> Held, string? Commit)> EnsureFreeAsync(
        GitClient git, string worktree, string adrPath, string baseRevision, IReadOnlySet<string> reserved, CancellationToken ct = default, string? judgedHead = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(reserved);
        var folder = (adrPath ?? string.Empty).Replace('\\', '/').Trim('/');
        if (folder.Length == 0 || !Directory.Exists(Path.Combine(worktree, folder)))
        {
            return ([], [], null);
        }

        var baseCommit = await ResolveAsync(worktree, baseRevision, ct).ConfigureAwait(false);
        var head = await ResolveAsync(worktree, "HEAD", ct).ConfigureAwait(false);
        if (baseCommit is null || head is null)
        {
            return ([], [], null);
        }

        var mergeBase = await OutputAsync(worktree, ["merge-base", head, baseCommit], ct).ConfigureAwait(false) is { Length: > 0 } found ? found : null;
        var atBase = await RecordsAtAsync(worktree, baseCommit, folder, ct).ConfigureAwait(false);
        var atMergeBase = mergeBase is null ? [] : await RecordsAtAsync(worktree, mergeBase, folder, ct).ConfigureAwait(false);
        var onDisk = (await RecordsAtAsync(worktree, head, folder, ct).ConfigureAwait(false)).Order(StringComparer.Ordinal).ToList();
        var mine = onDisk.Where(n => !atBase.Contains(n) && !atMergeBase.Contains(n)).ToList();
        if (mine.Count == 0)
        {
            return ([], [], null);
        }

        var takenOnBase = atBase.Select(Number).ToHashSet(StringComparer.Ordinal);
        var taken = new HashSet<string>(takenOnBase, StringComparer.Ordinal);
        taken.UnionWith(reserved);
        var next = onDisk.Select(Number).Concat(taken).Max(n => int.Parse(n, CultureInfo.InvariantCulture)) + 1;
        var held = new List<string>();
        var moves = new List<Move>();
        foreach (var name in mine)
        {
            var key = Number(name);
            if (!taken.Contains(key))
            {
                held.Add(key);
                taken.Add(key);
                continue;
            }

            var number = next++.ToString("0000", CultureInfo.InvariantCulture);
            moves.Add(new Move(name, number + name[key.Length..], key, number, !atMergeBase.Any(n => Number(n) == key)));
            held.Add(number);
            taken.Add(number);
        }

        if (moves.Count == 0)
        {
            return ([], held, null);
        }

        var commit = await ApplyAsync(git, worktree, folder, moves, mergeBase ?? baseCommit, judgedHead, ct).ConfigureAwait(false);
        return (moves.Select(m => new AdrRenumbering($"{folder}/{m.OldName}", $"{folder}/{m.NewName}", m.OldNumber, m.NewNumber)).ToList(), held, commit);
    }
}
