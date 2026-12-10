using Microsoft.Extensions.FileSystemGlobbing;

namespace Autopilot.Core.Paths;

public static class GlobMatcher
{
    /// <summary>Turns a path into a project-relative form with forward slashes and no leading "./".</summary>
    public static string Normalize(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);

        var path = relativePath.Replace('\\', '/');
        while (path.Contains("//", StringComparison.Ordinal))
        {
            path = path.Replace("//", "/", StringComparison.Ordinal);
        }

        while (true)
        {
            if (path.StartsWith("./", StringComparison.Ordinal))
            {
                path = path[2..];
            }
            else if (path.StartsWith('/'))
            {
                path = path[1..];
            }
            else
            {
                break;
            }
        }

        return path;
    }

    /// <summary>
    /// True when the project-relative path matches the glob patterns (case-insensitive). A pattern starting with "!" takes
    /// matches back: the last pattern that matches the path decides, so a later include wins over an earlier "!" pattern
    /// (for example <c>**/*Auth*.cs</c>, <c>!**/*Author*.cs</c>, <c>**/*Authority*.cs</c>). A list without "!" patterns
    /// is true when any pattern matches.
    /// </summary>
    public static bool IsMatch(string relativePath, IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(patterns);

        var path = Normalize(relativePath);
        if (path.Length == 0)
        {
            return false;
        }

        var list = patterns.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        if (list.Count == 0)
        {
            return false;
        }

        if (!list.Any(p => p.StartsWith('!')))
        {
            return Matches(path, list);
        }

        var result = false;
        foreach (var pattern in list)
        {
            var negated = pattern.StartsWith('!');
            var glob = negated ? pattern[1..].Trim() : pattern;
            if (glob.Length > 0 && Matches(path, [glob]))
            {
                result = !negated;
            }
        }

        return result;
    }

    private static bool Matches(string path, IReadOnlyList<string> patterns)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        foreach (var raw in patterns)
        {
            var pattern = Normalize(raw);
            matcher.AddInclude(pattern);

            // "**/x" must also match "x" at the project root.
            while (pattern.StartsWith("**/", StringComparison.Ordinal))
            {
                pattern = pattern[3..];
                if (pattern.Length > 0)
                {
                    matcher.AddInclude(pattern);
                }
            }
        }

        return matcher.Match(path).HasMatches;
    }
}
