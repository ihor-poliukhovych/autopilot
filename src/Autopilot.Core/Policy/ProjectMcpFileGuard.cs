using System.Text.RegularExpressions;

namespace Autopilot.Core.Policy;

/// <summary>
/// The rule that agents can neither read nor write a project's own <c>~/.autopilot/projects/&lt;project&gt;/.mcp.json</c> (ADR 0280): the file
/// can hold the command and the <c>env</c> block of a server that exists on one computer only. A path counts in two ways. By its text:
/// the last four parts are <c>.autopilot/projects/&lt;name&gt;/.mcp.json</c>. By its full path: it is <c>&lt;name&gt;/.mcp.json</c> in the projects
/// folder of the run's real workspace, wherever that is. Before both, <c>~</c>, environment variables, both slashes, any letter case,
/// <c>.</c> and <c>..</c>, 8.3 names, a trailing dot or space and a quote are taken out. Whatever tool and whatever extra folders a run
/// has, this comes first.
/// </summary>
internal static partial class ProjectMcpFileGuard
{
    private const string FileName = ".mcp.json";

    private static bool Same(string a, string b) => PolicyPath.Same(a, b);

    private static bool EndsWithFile(List<string> p) =>
        p.Count >= 4 && Same(p[^1], FileName) && Same(p[^3], "projects") && Same(p[^4], ".autopilot");

    private static List<List<string>> Reals(string? projectsFolder) =>
        string.IsNullOrWhiteSpace(projectsFolder) ? [] : PolicyPath.Folders(projectsFolder);

    private static bool IsRealFile(List<string> p, List<string> projects) =>
        p.Count == projects.Count + 2 && PolicyPath.CanBe(p[^1], FileName)
        && projects.Select((part, i) => PolicyPath.CanBe(p[i], part)).All(x => x);

    /// <summary>True when the path (a file tool's field or a shell word) is a project's own <c>.mcp.json</c>.</summary>
    public static bool NamesFile(string raw, string worktreeRoot, string? projectsFolder)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var reals = Reals(projectsFolder);
        return PolicyPath.Readings(raw, worktreeRoot).Any(p => EndsWithFile(p) || reals.Any(real => IsRealFile(p, real)));
    }

    /// <summary>
    /// True when a search of this folder would reach such a file: the project's folder, the <c>projects</c> folder or the <c>.autopilot</c>
    /// folder outside the worktree, and, for a search tool, a folder that holds the real projects folder or the one in the user profile.
    /// </summary>
    public static bool ReachesFile(string raw, string worktreeRoot, string? projectsFolder, bool searchTool = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var reals = Reals(projectsFolder);
        var trees = PolicyPath.Folders(worktreeRoot);
        var profiles = PolicyPath.Folders(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".autopilot"));

        // The first reading is held against the worktree as it is named; the others also against what a link to it leads to.
        return PolicyPath.Readings(raw, worktreeRoot)
            .Select((p, i) => Reaches(p, i == 0 ? trees.Take(1) : trees, reals, profiles, searchTool))
            .Any(x => x);
    }

    private static bool Reaches(List<string> p, IEnumerable<List<string>> trees, List<List<string>> reals, List<List<string>> profiles, bool searchTool)
    {
        if (reals.Any(real => (searchTool && PolicyPath.StartsWith(real, p)) || ((p.Count == real.Count || p.Count == real.Count + 1) && PolicyPath.StartsWith(p, real))))
        {
            return true;
        }

        if (trees.Any(tree => tree.Count > 0 && PolicyPath.StartsWith(p, tree)))
        {
            return false;
        }

        if ((p.Count >= 1 && Same(p[^1], ".autopilot"))
            || (p.Count >= 2 && Same(p[^1], "projects") && Same(p[^2], ".autopilot"))
            || (p.Count >= 3 && Same(p[^3], ".autopilot") && Same(p[^2], "projects")))
        {
            return true;
        }

        return searchTool && profiles.Any(profile => p.Count < profile.Count && PolicyPath.StartsWith(profile, p));
    }

    private static List<string> ProfileWorkspace() =>
        PolicyPath.Parts(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".autopilot"), string.Empty);

    /// <summary>
    /// True when a glob or a pattern names such a file, also with wildcards in the folder names. A relative pattern from a folder that
    /// neither holds a workspace nor lies in one counts only when its file name starts with <c>.m</c>, so that searches of the
    /// repository's own <c>.autopilot</c> folder (<c>.autopilot/**/*.md</c>) stay allowed.
    /// </summary>
    public static bool TextNamesFile(string text, string baseFolder, string? projectsFolder)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normal = text.Replace('\\', '/');
        foreach (Match match in TextPattern().Matches(normal))
        {
            var start = normal.LastIndexOfAny([' ', '\t', '\n', '\r', '=', '>', '<', '|', ';', '&'], match.Index) + 1;
            var word = normal[start..(match.Index + match.Length)];
            var fileName = match.Value[(match.Value.LastIndexOf('/') + 1)..];
            if (fileName.StartsWith(".m", StringComparison.OrdinalIgnoreCase) || !StaysRelative(word) || NearWorkspace(baseFolder, projectsFolder))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StaysRelative(string word) =>
        !word.StartsWith('/') && !word.StartsWith('~') && word.AsSpan().IndexOfAny(':', '$', '%') < 0 && !word.Split('/').Contains("..");

    private static bool NearWorkspace(string baseFolder, string? projectsFolder)
    {
        var guarded = new List<List<string>> { new(ProfileWorkspace()) { "projects" } };
        guarded.AddRange(Reals(projectsFolder));
        return PolicyPath.Folders(baseFolder).Any(from => guarded.Any(g => PolicyPath.StartsWith(g, from) || PolicyPath.StartsWith(from, g)));
    }

    // ".autopilot/", then "projects" or a folder name with a wildcard, then folders, then ".mcp.json", ".m..." or a wildcard name.
    [GeneratedRegex(@"\.autopilot/(?:projects|[^/\s]*[*?\[{][^/\s]*)(?:/[^/]*)*?/(?:\.mcp\.json|\.m[^/\s]*|[^/\s]*[*?\[{][^/\s]*)(?=$|[\s;|&<>)])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TextPattern();

    /// <summary>True when a shell command names such a file in any word, after an <c>=</c> or glued to a redirect, or in its whole text.</summary>
    public static bool ShellNamesFile(string command, string worktreeRoot, string? projectsFolder)
    {
        foreach (var candidate in PolicyPath.ShellWords(command))
        {
            if (NamesFile(candidate, worktreeRoot, projectsFolder) || ReachesFile(candidate, worktreeRoot, projectsFolder)
                || TextNamesFile(candidate, worktreeRoot, projectsFolder))
            {
                return true;
            }
        }

        // A quoted path with a space in it is split into words above, so the whole line is read once more.
        return TextNamesFile(command.Replace("\"", string.Empty, StringComparison.Ordinal).Replace("'", string.Empty, StringComparison.Ordinal), worktreeRoot, projectsFolder);
    }
}
