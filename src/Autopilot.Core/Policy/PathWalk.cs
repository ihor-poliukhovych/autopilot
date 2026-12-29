namespace Autopilot.Core.Policy;

/// <summary>A call that the rules refuse because of a path itself; the message is the reason of the deny.</summary>
internal sealed class PathDeniedException(string reason) : Exception(reason);

/// <summary>
/// What judging the paths of one call may cost, and links followed in the order the system follows them. A hook that runs too long may
/// not stop the call, so the work of a call is capped and a call above the cap is denied. A path that names a network share is never
/// followed: looking at it would contact the server.
/// </summary>
internal static class PathWalk
{
    public const int MaxPartsPerPath = 1024;
    public const int MaxStepsPerCall = 100_000;
    public const int MaxEntriesPerCall = 100_000;
    private const int MaxPathLength = 32_768;

    /// <summary>
    /// The most wall-clock time judging the paths of one call may take. The caps above count steps, not time, so on a slow network
    /// disk one call could still reach the hook's time limit (ADR 0299). Kept well under the hook's 120 s.
    /// </summary>
    public static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(30);

    private const string Limit = "the call's paths have more parts or links than can be checked (rule: path-limit)";

    /// <summary>
    /// The reason to deny a call whose paths took too long to check. The agent can act on it: the call was not run, so it can
    /// retry with a path inside the worktree that is not behind links or a slow disk.
    /// </summary>
    public const string TooSlow = "checking the call's paths took too long, so the call was blocked and not run; retry it with a path inside the worktree that has no links in it, or with fewer paths (rule: path-time-limit)";

    /// <summary>The reason to deny a path that names a network share.</summary>
    public const string Network = "a path that starts with '//', '\\\\' or '\\??\\' can name a network share, which agents cannot reach (rule: network-path)";

    [ThreadStatic]
    private static Call? _current;

    /// <summary>The counts and the answers already worked out for the call that is being evaluated on this thread.</summary>
    internal sealed class Call(IReadOnlyList<string> ownShares) : IDisposable
    {
        public IReadOnlyList<string> OwnShares { get; } = ownShares;

        public System.Diagnostics.Stopwatch Clock { get; } = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>Replaces <see cref="MaxTime"/> for this call; for tests.</summary>
        public TimeSpan? TimeLimit { get; set; }

        public bool OutOfTime => Clock.Elapsed > (TimeLimit ?? MaxTime);

        public int Steps { get; set; }

        public int Entries { get; set; }

        public Dictionary<(string Text, string Root), List<List<string>>> Readings { get; } = [];

        public Dictionary<string, List<List<string>>> Folders { get; } = new(StringComparer.Ordinal);

        public void Dispose() => _current = null;
    }

    public static Call? Current => _current;

    /// <summary>Starts a call. <paramref name="ownFolders"/> are the folders of the run: one that is on a share may be reached.</summary>
    public static Call Begin(IEnumerable<string?> ownFolders) =>
        _current = new Call([.. ownFolders.Where(f => f is not null && StartsAsShare(f)).Select(f => Slashed(f!).TrimEnd('/'))]);

    public static void Parts(int count)
    {
        if (count > MaxPartsPerPath)
        {
            throw new PathDeniedException(Limit);
        }
    }

    /// <summary>One entry of a folder walk; false when the call has walked as many as it may.</summary>
    public static bool Entry()
    {
        if (_current is null)
        {
            return true;
        }

        if (_current.OutOfTime)
        {
            throw new PathDeniedException(TooSlow);
        }

        return ++_current.Entries <= MaxEntriesPerCall;
    }

    /// <summary>True for a path that starts with two separators and is not in a folder of the run that does too.</summary>
    public static bool IsForeignShare(string path)
    {
        if (!StartsAsShare(path))
        {
            return false;
        }

        var text = Slashed(path);
        return !(_current?.OwnShares ?? []).Any(own => text.Equals(own, StringComparison.OrdinalIgnoreCase) || text.StartsWith(own + "/", StringComparison.OrdinalIgnoreCase));
    }

    // "\??\" is the form of the Windows object manager, which can name a share too ("\??\UNC\server").
    private static bool StartsAsShare(string path) =>
        path.Length >= 2 && path[0] is '/' or '\\'
        && (path[1] is '/' or '\\' || (path.Length >= 4 && path[1] == '?' && path[2] == '?' && path[3] is '/' or '\\'));

    private static string Slashed(string path) => path.Replace('\\', '/');

    /// <summary>
    /// The rooted path with every link followed and every <c>..</c> taken in the order of the parts, so that a <c>..</c> after a link
    /// leaves the folder the link leads to. Parts that do not exist yet stay as written.
    /// </summary>
    public static string Followed(string path)
    {
        var current = Path.GetPathRoot(path) ?? string.Empty;
        var rest = new Stack<string>();
        Push(rest, path[current.Length..]);
        var steps = 0;
        while (rest.TryPop(out var part))
        {
            if (++steps > MaxStepsPerCall || (_current is not null && ++_current.Steps > MaxStepsPerCall) || current.Length > MaxPathLength)
            {
                throw new PathDeniedException(Limit);
            }

            if (_current is { OutOfTime: true })
            {
                throw new PathDeniedException(TooSlow);
            }

            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                current = Path.GetDirectoryName(current) is { Length: > 0 } parent ? parent : current;
                continue;
            }

            var next = Path.Join(current, part);
            if (new DirectoryInfo(next).LinkTarget is not { } target)
            {
                current = next;
                continue;
            }

            if (IsForeignShare(target))
            {
                throw new PathDeniedException(Network);
            }

            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target)!;
                target = target[current.Length..];
            }

            Push(rest, target);
        }

        return current;
    }

    private static void Push(Stack<string> rest, string path)
    {
        var parts = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        Parts(parts.Length);
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            rest.Push(parts[i]);
        }
    }
}
