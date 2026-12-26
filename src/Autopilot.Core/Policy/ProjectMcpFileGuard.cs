using System.Text.RegularExpressions;

namespace Autopilot.Core.Policy;

/// <summary>
/// The rule that agents can neither read nor write a project's own <c>~/.autopilot/projects/&lt;project&gt;/.mcp.json</c> (ADR 0280): the file
/// can hold the command and the <c>env</c> block of a server that exists on one computer only. It judges the text of a path, so it needs no
/// workspace root: a path counts when its last four parts are <c>.autopilot/projects/&lt;name&gt;/.mcp.json</c> after <c>~</c>, environment
/// variables, both slashes, any letter case, <c>.</c> and <c>..</c>, a trailing dot or space and a quote are taken out. Whatever tool and
/// whatever extra folders a run has, this comes first.
/// </summary>
internal static partial class ProjectMcpFileGuard
{
    [GeneratedRegex(@"\$\{(?<a>[A-Za-z_][A-Za-z0-9_]*)\}|\$env:(?<b>[A-Za-z_][A-Za-z0-9_]*)|\$(?<c>[A-Za-z_][A-Za-z0-9_]*)|%(?<d>[A-Za-z_][A-Za-z0-9_]*)%", RegexOptions.IgnoreCase)]
    private static partial Regex Variable();

    /// <summary>The path parts of <paramref name="raw"/>, with variables and <c>~</c> expanded and <c>.</c>, <c>..</c> and empty parts taken out.</summary>
    private static List<string> Parts(string raw, string worktreeRoot)
    {
        var text = raw.Trim().Trim('"', '\'', '`');
        text = Variable().Replace(text, m =>
        {
            var name = m.Groups["a"].Success ? m.Groups["a"].Value : m.Groups["b"].Success ? m.Groups["b"].Value : m.Groups["c"].Success ? m.Groups["c"].Value : m.Groups["d"].Value;
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(value) ? m.Value : value;
        });
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/" + (text.Length > 2 ? text[2..] : string.Empty);
        }

        text = text.Replace('\\', '/');
        var streamAt = text.IndexOf("::", StringComparison.Ordinal);
        if (streamAt >= 0)
        {
            text = text[..streamAt];
        }

        var rooted = text.StartsWith('/') || (text.Length >= 2 && text[1] == ':');
        var parts = new List<string>();
        if (!rooted && !string.IsNullOrWhiteSpace(worktreeRoot))
        {
            Collapse(parts, worktreeRoot.Replace('\\', '/'));
        }

        Collapse(parts, text);
        return parts;
    }

    private static void Collapse(List<string> parts, string text)
    {
        foreach (var raw in text.Split('/'))
        {
            var part = raw.TrimEnd('.', ' ');
            if (raw == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..")
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            if (part.Length > 0)
            {
                parts.Add(part);
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool EndsWithFile(List<string> p) =>
        p.Count >= 4 && Same(p[^1], ".mcp.json") && Same(p[^3], "projects") && Same(p[^4], ".autopilot");

    /// <summary>True when the path (a file tool's field or a shell word) is a project's own <c>.mcp.json</c>.</summary>
    public static bool NamesFile(string raw, string worktreeRoot) => !string.IsNullOrWhiteSpace(raw) && EndsWithFile(Parts(raw, worktreeRoot));

    /// <summary>
    /// True when a search of this folder would reach such a file: the project's folder, the <c>projects</c> folder or the <c>.autopilot</c>
    /// folder outside the worktree, or the user profile folder that holds it. Used for Grep, Glob and shell words.
    /// </summary>
    public static bool ReachesFile(string raw, string worktreeRoot, bool includeProfile = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var p = Parts(raw, worktreeRoot);
        var tree = new List<string>();
        Collapse(tree, worktreeRoot.Replace('\\', '/'));
        if (tree.Count > 0 && p.Count >= tree.Count && p.Take(tree.Count).SequenceEqual(tree, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (p.Count >= 1 && Same(p[^1], ".autopilot"))
        {
            return true;
        }

        if (p.Count >= 2 && Same(p[^1], "projects") && Same(p[^2], ".autopilot"))
        {
            return true;
        }

        if (p.Count >= 3 && Same(p[^3], ".autopilot") && Same(p[^2], "projects"))
        {
            return true;
        }

        if (!includeProfile)
        {
            return false;
        }

        var profile = new List<string>();
        Collapse(profile, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/'));
        profile.Add(".autopilot");
        return p.Count < profile.Count && p.SequenceEqual(profile.Take(p.Count), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True when a glob or a pattern names such a file, also with wildcards in the folder names.</summary>
    public static bool TextNamesFile(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return TextPattern().IsMatch(text.Replace('\\', '/'));
    }

    // ".autopilot/", then "projects" or a folder name with a wildcard, then folders, then ".mcp.json", ".m..." or a wildcard name.
    [GeneratedRegex(@"\.autopilot/(?:projects|[^/\s]*[*?\[{][^/\s]*)(?:/[^/]*)*?/(?:\.mcp\.json|\.m[^/\s]*|[^/\s]*[*?\[{][^/\s]*)(?=$|[\s;|&<>)])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TextPattern();

    /// <summary>True when a shell command names such a file in any word, after an <c>=</c> or glued to a redirect, or in its whole text.</summary>
    public static bool ShellNamesFile(string command, string worktreeRoot)
    {
        foreach (var token in command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidates = new List<string> { token };
            var eq = token.IndexOf('=');
            if (eq >= 0)
            {
                candidates.Add(token[(eq + 1)..]);
            }

            var redirect = token.TrimStart('0', '1', '2', '&');
            if (redirect.StartsWith('>'))
            {
                candidates.Add(redirect.TrimStart('>'));
            }

            if (candidates.Any(c => NamesFile(c, worktreeRoot) || ReachesFile(c, worktreeRoot) || TextNamesFile(c)))
            {
                return true;
            }
        }

        // A quoted path with a space in it is split into words above, so the whole line is read once more.
        return TextNamesFile(command.Replace("\"", string.Empty, StringComparison.Ordinal).Replace("'", string.Empty, StringComparison.Ordinal));
    }
}
