using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// What a test file takes from the rest of its test project (ADR 0303): the assertion helpers that other C# files declare (a
/// base class, a shared support class) and a global using of Moq. The project is the nearest folder above the file that holds
/// a *.csproj. Its files are read and indexed once, and a file is parsed, once, only when its text can declare a method that a
/// changed test file calls. No link is followed, so nothing outside the worktree is read, and what cannot be read is left out.
/// </summary>
internal sealed partial class ProjectHelpers
{
    /// <param name="Foreign">The calls of the test file that a helper of another file answers, or null.</param>
    /// <param name="Moq">The test file uses Moq, so a Verify without a lambda is a check.</param>
    public readonly record struct Use(Regex? Foreign, bool Moq);

    /// <summary>A project folder with more C# files than this gives no helpers and no global using: a *.csproj at the root of a
    /// large repository would make every check read all of it.</summary>
    private const int MostFiles = 5000;

    // A link is a reparse point: it is skipped, so a loop of links ends and a link out of the worktree is not followed.
    private static readonly EnumerationOptions Readable = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    private sealed record Project(Dictionary<string, string> Files, bool Moq)
    {
        /// <summary>Name to the files with a line that starts like a declaration of it.</summary>
        public Dictionary<string, HashSet<string>> Declaring { get; } = Index(Files, DeclarationShape());

        public HashSet<string> Types { get; } = [.. Index(Files, TypeShape()).Keys];

        /// <summary>The asserting helpers of each file parsed so far, by its own assertions only.</summary>
        public Dictionary<string, List<(string Name, string Class)>> Parsed { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // A line that starts with modifiers, a type and the name, or a name that a lambda is assigned to. A call after "await",
    // "return" or "new" is not one.
    [GeneratedRegex(@"^[ \t]*(?:\[[^\]\n]*\][ \t]*)*(?:(?:public|private|protected|internal|static|async|virtual|override|sealed|new|unsafe)[ \t]+)*(?!(?:await|return|new|throw|else|yield|var)\b)(?:\([^()\n]*\)|[\w.]+(?:<.*>)?)(?:\[[\],]*\])?\??[ \t]+(?<name>[A-Za-z_]\w*)[ \t]*(?:<[^()\n]*>)?[ \t]*\(|\b(?<name>[A-Za-z_]\w*)[ \t]*=[ \t]*(?:async[ \t]+)?(?:\(|[A-Za-z_]\w*[ \t]*=>)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex DeclarationShape();

    [GeneratedRegex(@"\b(?:class|record|struct)\s+(?<name>\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex TypeShape();

    private readonly Dictionary<string, Project> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _limit;
    private readonly Func<string, string> _read;

    /// <summary>The longest the scan of one project may take. When it is reached, the readings go on without helpers.</summary>
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(30);

    /// <param name="limit">The time limit of the scan of one project; <see cref="DefaultLimit"/> when null.</param>
    /// <param name="read">How a file is read; a test injects a slow one.</param>
    public ProjectHelpers(TimeSpan? limit = null, Func<string, string>? read = null)
    {
        _limit = limit ?? DefaultLimit;
        _read = read ?? File.ReadAllText;
    }

    [GeneratedRegex(@"(?<![\w$.])(?<!\bnew\s+)(?:this\.)?(?<name>[A-Za-z_]\w*)\s*(?:<[^()]*>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex PlainCall();

    [GeneratedRegex(@"(?<![\w$.])(?<receiver>[A-Za-z_]\w*)(?:<[^()]*>)?\s*\.\s*(?<name>[A-Za-z_]\w*)\s*(?:<[^()]*>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex DottedCall();

    [GeneratedRegex(@"^\s*(global\s+)?using\s+(static\s+)?Moq\b", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex MoqUsing();

    [GeneratedRegex(@"^\s*global\s+using\s+(static\s+)?Moq\b", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex GlobalMoqUsing();

    [GeneratedRegex(@"<Using\s+Include=""Moq\b", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectMoqUsing();

    public Use For(string worktree, string path, string before, string now)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return default;
        }

        var self = Path.GetFullPath(Path.Combine(worktree, path));
        var project = Folder(Path.GetFullPath(worktree), self) is { } root ? Load(root) : null;
        var moq = MoqUsing().IsMatch(before) || MoqUsing().IsMatch(now) || project?.Moq == true;
        return new Use(project is null ? null : Followed(project, self, path, before, now), moq);
    }

    private static Regex? Followed(Project project, string self, string path, string before, string now)
    {
        string[] versions = [before, now];
        var code = string.Join('\n', versions.Select(v => AssertionStatements.CodeOf(v, path)));
        var declared = AssertionStatements.Bodies(before, path).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        declared.IntersectWith(AssertionStatements.Bodies(now, path).Select(m => m.Name));
        var plain = PlainCall().Matches(code).Select(m => m.Groups["name"].Value)
            .Where(n => !declared.Contains(n) && !AssertionStatements.IsKeyword(n)).ToHashSet(StringComparer.Ordinal);
        var dotted = DottedCall().Matches(code).Select(m => (Receiver: m.Groups["receiver"].Value, Name: m.Groups["name"].Value))
            .Where(c => c.Receiver == "base" || project.Types.Contains(c.Receiver)).ToHashSet();
        var wanted = plain.Union(dotted.Select(c => c.Name)).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return null;
        }

        var files = Declaring(project, wanted);
        var found = Asserting(project, files, through: null);

        // One more step: a helper of one file that asserts through a helper of another.
        var next = files.SelectMany(f => AssertionStatements.Bodies(project.Files[f], f))
            .Where(m => wanted.Contains(m.Name) && !found.ContainsKey(m.Name))
            .SelectMany(m => m.Body.SelectMany(l => PlainCall().Matches(l).Concat(DottedCall().Matches(l))))
            .Select(m => m.Groups["name"].Value)
            .Where(n => !AssertionStatements.IsKeyword(n)).ToHashSet(StringComparer.Ordinal);
        if (next.Count > 0)
        {
            var second = Asserting(project, Declaring(project, next), through: null)
                .Where(h => next.Contains(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal);
            if (second.Count > 0)
            {
                found = Asserting(project, files, second);
            }
        }

        bool Elsewhere(string name) => found.TryGetValue(name, out var by) && by.Any(d => !string.Equals(d.File, self, StringComparison.OrdinalIgnoreCase));
        return Calls(
            [.. plain.Where(Elsewhere)],
            [.. dotted.Where(c => c.Receiver == "base" ? Elsewhere(c.Name) : found.TryGetValue(c.Name, out var by) && by.Any(d => d.Class == c.Receiver))]);
    }

    // The asserting helpers of the files: name to the files and classes that declare it.
    private static Dictionary<string, List<(string File, string Class)>> Asserting(Project project, List<string> files,
        Dictionary<string, List<(string File, string Class)>>? through)
    {
        var result = new Dictionary<string, List<(string File, string Class)>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var content = project.Files[file];
            List<(string Name, string Class)>? helpers;
            if (through is not null)
            {
                // A method the file declares itself is not taken over from another file.
                var own = AssertionStatements.Bodies(content, file).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
                var others = through.Where(h => !own.Contains(h.Key)).ToList();
                helpers = Parse(project, file, Calls([.. others.Select(h => h.Key)], [.. others.SelectMany(h => h.Value.Select(d => (d.Class, h.Key)))]));
            }
            else if (!project.Parsed.TryGetValue(file, out helpers))
            {
                project.Parsed[file] = helpers = Parse(project, file, foreign: null);
            }

            foreach (var (name, type) in helpers)
            {
                result.TryAdd(name, []);
                result[name].Add((file, type));
            }
        }

        return result;
    }

    // The methods of the file that assert, each with the class that declares it.
    private static List<(string Name, string Class)> Parse(Project project, string file, Regex? foreign)
    {
        var content = project.Files[file];
        var pattern = RedTestGuard.AssertionsWithMocks(project.Moq || MoqUsing().IsMatch(content));
        var helpers = AssertionStatements.Helpers(content, file, new AssertionStatements.Reading(pattern, Extended: true, foreign));
        return helpers.Count == 0 ? [] : [.. AssertionStatements.Methods(content, file, extended: true)
            .Select(m => m.Bare.Split(" > "))
            .Where(parts => helpers.Contains(parts[^1]))
            .Select(parts => (parts[^1], parts.Length > 1 ? parts[^2] : string.Empty))];
    }

    private static Regex? Calls(List<string> plain, List<(string Receiver, string Name)> dotted)
    {
        var shapes = new List<string>();
        if (plain.Count > 0)
        {
            shapes.Add(AssertionStatements.CallOf(plain).ToString());
        }

        shapes.AddRange(dotted.Where(c => c.Receiver.Length > 0).Distinct().GroupBy(c => c.Receiver, StringComparer.Ordinal).Select(g =>
            $@"(?<![\w$.]){g.Key}(?:<[^()]*>)?\s*\.\s*(?<name>{string.Join('|', g.Select(c => c.Name))})\s*(?:<[^()]*>)?\s*\("));
        return shapes.Count == 0 ? null : new Regex(string.Join('|', shapes), RegexOptions.CultureInvariant);
    }

    private static List<string> Declaring(Project project, HashSet<string> names) =>
        [.. names.SelectMany(n => project.Declaring.GetValueOrDefault(n) ?? []).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static Dictionary<string, HashSet<string>> Index(Dictionary<string, string> files, Regex shape)
    {
        var index = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (file, text) in files)
        {
            foreach (Match match in shape.Matches(text))
            {
                var name = match.Groups["name"].Value;
                if (!index.TryGetValue(name, out var holders))
                {
                    index[name] = holders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                holders.Add(file);
            }
        }

        return index;
    }

    // The nearest folder above the file that holds a *.csproj, within the worktree. Null when a folder on the way is a link:
    // what it leads to may be outside.
    private static string? Folder(string worktree, string file)
    {
        string? found = null;
        for (var dir = Path.GetDirectoryName(file); dir is not null && dir.StartsWith(worktree, StringComparison.OrdinalIgnoreCase); dir = Path.GetDirectoryName(dir))
        {
            if (dir.Length > worktree.Length && new DirectoryInfo(dir).LinkTarget is not null)
            {
                return null;
            }

            found ??= Entries(dir, "*.csproj", folders: false).Count > 0 ? dir : null;
        }

        return found;
    }

    // What the folder holds, without links and without what cannot be read.
    private static List<string> Entries(string folder, string pattern, bool folders)
    {
        try
        {
            return [.. folders ? Directory.EnumerateDirectories(folder, pattern, Readable) : Directory.EnumerateFiles(folder, pattern, Readable)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The C# and project files under the folder, build output and packages aside. Null when there are too many.
    private static List<string>? Sources(string root, CancellationToken stop)
    {
        var files = new List<string>();
        var folders = new Stack<string>([root]);
        while (folders.TryPop(out var folder) && !stop.IsCancellationRequested)
        {
            files.AddRange(Entries(folder, "*.cs*", folders: false)
                .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
            if (files.Count > MostFiles)
            {
                return null;
            }

            foreach (var inner in Entries(folder, "*", folders: true).Where(f => Path.GetFileName(f) is not ("bin" or "obj" or "node_modules" or ".git")))
            {
                folders.Push(inner);
            }
        }

        return files;
    }

    private Project Load(string root)
    {
        if (_projects.TryGetValue(root, out var known))
        {
            return known;
        }

        var scan = new Scan();
        using var stop = new CancellationTokenSource();
        var task = Task.Run(() => ReadAll(root, scan, stop.Token));
        bool finished;
        try
        {
            finished = task.Wait(_limit);
        }
        catch (AggregateException)
        {
            finished = false;
        }

        // Past the limit the readings go on without helpers; the scan is told to stop and its files are not used.
        stop.Cancel();
        return _projects[root] = finished ? new Project(scan.Files, scan.Moq) : new Project([], scan.Moq);
    }

    private sealed class Scan
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public volatile bool Moq;
    }

    // A regular file is not empty when it holds text, and a pipe or a device file reports no size: it is skipped, never opened,
    // because opening a pipe waits for a writer for ever. An empty file declares nothing.
    private static bool IsRegular(string file)
    {
        try
        {
            return new FileInfo(file).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ReadAll(string root, Scan scan, CancellationToken stop)
    {
        foreach (var file in Sources(root, stop) ?? [])
        {
            if (stop.IsCancellationRequested)
            {
                return;
            }

            var source = file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            if (!IsRegular(file))
            {
                continue;
            }

            try
            {
                var text = _read(file);
                scan.Moq |= source ? text.Contains("global using", StringComparison.Ordinal) && GlobalMoqUsing().IsMatch(text) : ProjectMoqUsing().IsMatch(text);
                if (source)
                {
                    scan.Files[Path.GetFullPath(file)] = text;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file that cannot be read declares no helper we can see.
            }
        }
    }
}
