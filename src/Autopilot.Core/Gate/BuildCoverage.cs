using System.Text.RegularExpressions;

namespace Autopilot.Core.Gate;

/// <summary>
/// Which changed projects the configured build command does not build (ADR 0108). A <c>dotnet build</c> of a solution or
/// a project builds the projects it lists and what they reference; a changed project outside that set was never compiled.
/// Anything this cannot read (another build tool, no solution found) says nothing is missing: it never guesses.
/// </summary>
public static partial class BuildCoverage
{
    [GeneratedRegex("\"([^\"]+\\.csproj)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectPathPattern();

    /// <summary>The changed projects (paths relative to <paramref name="root"/>) that <paramref name="buildCommand"/> does not build.</summary>
    public static IReadOnlyList<string> Missing(string? buildCommand, string root, ProjectGraph graph, IReadOnlyList<string> changed)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(changed);
        if (changed.Count == 0 || !IsDotnetBuild(buildCommand))
        {
            return [];
        }

        var full = Path.GetFullPath(root);
        var targets = Targets(buildCommand!).ToList();
        if (targets.Count == 0)
        {
            targets = [.. Directory.EnumerateFiles(full, "*.sln").Concat(Directory.EnumerateFiles(full, "*.slnx"))
                .Select(f => Path.GetFileName(f))];
        }

        var built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var file = Path.GetFullPath(Path.Combine(full, target));
            var relative = Path.GetRelativePath(full, file).Replace('\\', '/');
            if (file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                built.Add(relative);
                continue;
            }

            if (!File.Exists(file))
            {
                return [];
            }

            var listed = ProjectPathPattern().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value).ToList();
            if (listed.Count == 0)
            {
                return [];
            }

            foreach (var path in listed)
            {
                var project = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, path.Replace('\\', '/')));
                built.Add(Path.GetRelativePath(full, project).Replace('\\', '/'));
            }
        }

        // What a built project references is built with it.
        var queue = new Queue<string>(built);
        while (queue.Count > 0)
        {
            if (graph.References.TryGetValue(queue.Dequeue(), out var refs))
            {
                foreach (var r in refs.Where(built.Add))
                {
                    queue.Enqueue(r);
                }
            }
        }

        return [.. changed.Where(p => !built.Contains(p))];
    }

    /// <summary>The configured build command for one project: its solution or project argument is replaced by <paramref name="project"/>.</summary>
    public static string BuildCommandFor(string buildCommand, string project)
    {
        var kept = Tokens(buildCommand).Skip(2).Where(t => !IsTarget(t));
        return $"dotnet build \"{project}\" {string.Join(' ', kept)}".TrimEnd();
    }

    private static bool IsDotnetBuild(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var tokens = Tokens(command).ToList();
        return tokens.Count >= 2
            && string.Equals(tokens[0], "dotnet", StringComparison.OrdinalIgnoreCase)
            && string.Equals(tokens[1], "build", StringComparison.OrdinalIgnoreCase)
            && !command.Contains("&&", StringComparison.Ordinal) && !command.Contains(';', StringComparison.Ordinal);
    }

    private static IEnumerable<string> Tokens(string command) =>
        Regex.Matches(command.Trim(), "\"[^\"]*\"|\\S+").Select(m => m.Value);

    private static IEnumerable<string> Targets(string command) =>
        Tokens(command).Skip(2).Where(IsTarget).Select(t => t.Trim('"'));

    private static bool IsTarget(string token)
    {
        var bare = token.Trim('"');
        return !token.StartsWith('-')
            && (bare.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                || bare.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                || bare.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)
                || bare.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
    }
}
