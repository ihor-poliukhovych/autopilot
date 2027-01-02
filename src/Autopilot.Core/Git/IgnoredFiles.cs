using System.IO.Enumeration;

namespace Autopilot.Core.Git;

/// <summary>
/// The ignored files that were in a worktree before a review, each with its size, time and mode. They are never read. A move
/// keeps these, so a new or changed file that looks exactly like an earlier ignored file that is gone is that file.
/// </summary>
internal sealed class IgnoredFiles(WorktreeFiles files)
{
    // Made again by the next build or test run, so a missing one says nothing about a moved file.
    private static readonly string[] BuildOutput =
    [
        "bin/", "obj/", "dist/", "build/", "out/", "target/", "artifacts/", "__pycache__/", ".vs/", ".next/", ".angular/", ".nx/", ".vite/", ".turbo/", ".gradle/", ".cache/", ".pytest_cache/",
        "*.o", "*.obj", "*.pyc", "*.class", "*.pdb", "*.tsbuildinfo", .. GitClient.RunOutputPatterns,
    ];

    private readonly Dictionary<string, string> _looks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _owners = new(StringComparer.Ordinal);

    /// <summary>New or changed files that may be an earlier ignored file and could not be moved back. They must not be deleted or replaced.</summary>
    public HashSet<string> Kept { get; } = new(StringComparer.Ordinal);

    /// <summary>What was moved back or kept, for the log.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Records an ignored path; git names an ignored folder as one path that ends with a '/'.</summary>
    public void Add(string path)
    {
        foreach (var (file, look) in Looks(path))
        {
            if (_looks.TryAdd(file, look))
            {
                (_owners.TryGetValue(look, out var owners) ? owners : _owners[look] = []).Add(file);
            }
        }
    }

    /// <summary>
    /// Moves an earlier ignored file back when exactly one of <paramref name="candidates"/> looks like it and its place is free;
    /// files written at the same moment can look the same, and then the end of the path has to tell them apart.
    /// In any other case the candidates stay (<see cref="Kept"/>). Nothing is ever overwritten.
    /// </summary>
    public void MoveBack(IEnumerable<string> candidates)
    {
        foreach (var group in candidates.Distinct(StringComparer.Ordinal).Where(c => !Kept.Contains(c)).GroupBy(files.Look).ToList())
        {
            // When every earlier file is where it was, the candidate is only a copy that took the time along.
            if (!_owners.TryGetValue(group.Key, out var owners) || owners.All(o => files.Look(o) == group.Key))
            {
                continue;
            }

            var found = group.ToList();
            foreach (var (candidate, owner) in Pairs(found, owners))
            {
                if (TryMove(candidate, owner))
                {
                    found.Remove(candidate);
                    Notes.Add($"{candidate} was the ignored file {owner} and was moved back");
                }
            }

            if (found.Count == 0)
            {
                continue;
            }

            Kept.UnionWith(found);
            Notes.Add($"{WorktreeCleanup.Names(found)} may be the ignored file {WorktreeCleanup.Names(owners)} that was there before and was not touched");
        }
    }

    /// <summary>
    /// The earlier ignored files that are gone and were not found: not among <see cref="Kept"/>, and not under another
    /// ignored name (<paramref name="ignoredNow"/>). Build output is left out.
    /// </summary>
    public async Task<IReadOnlyList<string>> MissingAsync(Func<Task<IEnumerable<string>>> ignoredNow)
    {
        var gone = _looks.Where(f => files.Look(f.Key) == WorktreeFiles.Absent && !IsBuildOutput(f.Key)).ToList();
        if (gone.Count == 0)
        {
            return [];
        }

        var seen = Kept.Select(files.Look).ToHashSet(StringComparer.Ordinal);
        foreach (var (file, look) in (await ignoredNow().ConfigureAwait(false)).SelectMany(Looks))
        {
            if (!_looks.TryGetValue(file, out var earlier) || earlier != look)
            {
                seen.Add(look);
            }
        }

        return [.. gone.Where(f => !seen.Contains(f.Value)).Select(f => f.Key)];
    }

    // The only two that there are, or those whose longest common end ("d1/a.txt", then "a.txt") no other path of the group has.
    private static List<(string Candidate, string Owner)> Pairs(List<string> candidates, List<string> owners)
    {
        if (candidates.Count == 1 && owners.Count == 1)
        {
            return [(candidates[0], owners[0])];
        }

        var pairs = new List<(string Candidate, string Owner)>();
        var (left, right) = (candidates.ToHashSet(StringComparer.Ordinal), owners.ToHashSet(StringComparer.Ordinal));
        for (var depth = owners.Max(o => o.Count(c => c == '/')) + 1; depth > 0 && left.Count > 0 && right.Count > 0; depth--)
        {
            var ends = right.ToLookup(o => End(o, depth), StringComparer.Ordinal);
            foreach (var same in left.GroupBy(c => End(c, depth), StringComparer.Ordinal).Where(g => g.Key.Length > 0 && g.Count() == 1 && ends[g.Key].Count() == 1).ToList())
            {
                pairs.Add((same.First(), ends[same.Key].First()));
                left.Remove(pairs[^1].Candidate);
                right.Remove(pairs[^1].Owner);
            }
        }

        return pairs;

        // Empty for a path with fewer names than that.
        static string End(string path, int names)
        {
            var at = path.Length;
            for (; names > 0 && at > 0; names--)
            {
                at = path.LastIndexOf('/', at - 1);
            }

            return names > 0 ? string.Empty : path[(at + 1)..];
        }
    }

    private bool TryMove(string from, string to)
    {
        try
        {
            if (files.Look(to) != WorktreeFiles.Absent || files.InTheWay(to))
            {
                return false;
            }

            files.Move(from, to);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // An empty file holds no work, and many lock files are empty.
    private IEnumerable<(string File, string Look)> Looks(string path) =>
        (path.EndsWith('/') ? files.FilesBelow(path) : [path])
            .Select(f => (File: f, Look: files.Look(f)))
            .Where(f => f.Look is not (WorktreeFiles.Absent or WorktreeFiles.Folder) && !f.Look.StartsWith("file 0 ", StringComparison.Ordinal));

    private static bool IsBuildOutput(string path)
    {
        var names = path.Split('/');
        return BuildOutput.Any(pattern => pattern.EndsWith('/')
            ? names.SkipLast(1).Contains(pattern[..^1], StringComparer.OrdinalIgnoreCase)
            : names.Any(n => FileSystemName.MatchesSimpleExpression(pattern, n)));
    }
}
