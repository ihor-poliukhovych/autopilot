using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Policy;

/// <summary>
/// The parts of a path as the file system would read its text, for the rules that guard one file wherever it is named
/// (<see cref="ProjectMcpFileGuard"/>, <see cref="RunConfigGuard"/>).
/// </summary>
internal static partial class PolicyPath
{
    [GeneratedRegex(@"\$\{(?<a>[A-Za-z_][A-Za-z0-9_]*)\}|\$env:(?<b>[A-Za-z_][A-Za-z0-9_]*)|\$(?<c>[A-Za-z_][A-Za-z0-9_]*)|%(?<d>[A-Za-z_][A-Za-z0-9_]*)%", RegexOptions.IgnoreCase)]
    private static partial Regex Variable();

    [GeneratedRegex(@"~\d")]
    private static partial Regex ShortName();

    /// <summary>The path parts of <paramref name="raw"/>, with variables and <c>~</c> expanded and <c>.</c>, <c>..</c> and empty parts taken out.</summary>
    public static List<string> Parts(string raw, string worktreeRoot)
    {
        var text = ExpandHome(ExpandVariables(Unquoted(raw))).Replace('\\', '/');
        PathWalk.Parts(text.AsSpan().Count('/') + worktreeRoot.AsSpan().Count('/') + worktreeRoot.AsSpan().Count('\\'));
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
        ExpandShortNames(parts);
        return parts;
    }

    /// <summary>
    /// Every way the text of a path can be read; a rule denies when one of them matches. The first is <see cref="Parts"/>. The others
    /// are what the file system makes of the text, where a folder name of dots or spaces, <c>$NAME</c> and <c>~</c> may stand as
    /// written, each also with its links followed (<see cref="PathWalk.Followed"/>). A network share is read by its text only.
    /// </summary>
    public static List<List<string>> Readings(string raw, string worktreeRoot)
    {
        var call = PathWalk.Current;
        if (call is not null && call.Readings.TryGetValue((raw, worktreeRoot), out var known))
        {
            return known;
        }

        var readings = new List<List<string>> { Parts(raw, worktreeRoot) };
        var text = Unquoted(raw);
        foreach (var spelling in new[] { text, ExpandHome(text), ExpandHome(ExpandVariables(text)) }.Where(s => s.Length > 0).Distinct(StringComparer.Ordinal))
        {
            try
            {
                var rootKnown = Path.IsPathFullyQualified(worktreeRoot);
                var full = rootKnown ? Path.GetFullPath(spelling, worktreeRoot) : Path.GetFullPath(spelling);
                Add(readings, Split(full));
                if (PathWalk.IsForeignShare(spelling))
                {
                    continue;
                }

                Add(readings, Split(PathWalk.Followed(full)));

                // As written too: the system takes a ".." after a link from where the link leads.
                var written = Path.IsPathFullyQualified(spelling) ? spelling : rootKnown && !Path.IsPathRooted(spelling) ? Path.Join(worktreeRoot, spelling) : null;
                if (written is not null)
                {
                    Add(readings, Split(PathWalk.Followed(written)));
                }
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                // Not a path the file system can read; the readings of its text stay.
            }
        }

        call?.Readings.Add((raw, worktreeRoot), readings);
        return readings;
    }

    /// <summary>A guarded folder by its own name and, when a link leads to it, by the name of what the link leads to.</summary>
    public static List<List<string>> Folders(string folder)
    {
        var call = PathWalk.Current;
        if (call is not null && call.Folders.TryGetValue(folder, out var known))
        {
            return known;
        }

        var folders = new List<List<string>> { Parts(folder, string.Empty) };
        if (Path.IsPathFullyQualified(folder))
        {
            try
            {
                var full = Path.GetFullPath(folder);
                Add(folders, Split(full));
                Add(folders, Split(PathWalk.Followed(full)));
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                // As above: the folder is still guarded by its name.
            }
        }

        call?.Folders.Add(folder, folders);
        return folders;
    }

    private static bool IsUnreadable(Exception ex) => ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException;

    private static void Add(List<List<string>> readings, List<string> parts)
    {
        if (!readings.Exists(r => r.SequenceEqual(parts, StringComparer.Ordinal)))
        {
            readings.Add(parts);
        }
    }

    /// <summary>The parts of an already resolved path, as written.</summary>
    private static List<string> Split(string full)
    {
        var parts = full.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.TrimEnd('.', ' ') is { Length: > 0 } trimmed ? trimmed : p).ToList();
        ExpandShortNames(parts);
        return parts;
    }

    /// <summary>The text of a path as <see cref="Parts"/> takes it: unquoted, with variables and <c>~</c> expanded.</summary>
    public static string Expanded(string raw) => ExpandHome(ExpandVariables(Unquoted(raw)));

    private static string Unquoted(string raw) => raw.Trim().Trim('"', '\'', '`');

    private static string ExpandVariables(string text) => Variable().Replace(text, m =>
    {
        var name = m.Groups["a"].Success ? m.Groups["a"].Value : m.Groups["b"].Success ? m.Groups["b"].Value : m.Groups["c"].Success ? m.Groups["c"].Value : m.Groups["d"].Value;
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? m.Value : value;
    });

    private static string ExpandHome(string text) =>
        text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/" + (text.Length > 2 ? text[2..] : string.Empty)
            : text;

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

    /// <summary>Windows 8.3 names (<c>AUTOPI~1</c>) are replaced by the long names, as far as the path exists.</summary>
    private static void ExpandShortNames(List<string> parts)
    {
        if (!OperatingSystem.IsWindows() || !parts.Any(p => ShortName().IsMatch(p)) || parts[0].Length != 2 || parts[0][1] != ':')
        {
            return;
        }

        for (var count = parts.Count; count > 1; count--)
        {
            var buffer = new char[1024];
            var length = (int)GetLongPathName(string.Join('\\', parts.Take(count)), buffer, (uint)buffer.Length);
            if (length > 0 && length < buffer.Length)
            {
                var expanded = new string(buffer, 0, length).Split('\\', StringSplitOptions.RemoveEmptyEntries);
                parts.RemoveRange(0, count);
                parts.InsertRange(0, expanded);
                return;
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, [Out] char[] longPath, uint bufferLength);

    /// <summary>The words of a shell command, and what follows an <c>=</c> or a redirect glued to its target.</summary>
    public static IEnumerable<string> ShellWords(string command)
    {
        foreach (var token in command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            yield return token;
            var eq = token.IndexOf('=');
            if (eq >= 0)
            {
                yield return token[(eq + 1)..];
            }

            var redirect = token.TrimStart('0', '1', '2', '&');
            if (redirect.StartsWith('>'))
            {
                yield return redirect.TrimStart('>');
            }
        }
    }

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is <paramref name="start"/> or lies in it.</summary>
    public static bool StartsWith(List<string> path, List<string> start) =>
        path.Count >= start.Count && path.Take(start.Count).SequenceEqual(start, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when a path part, which may hold wildcards, can stand for <paramref name="name"/>.</summary>
    public static bool CanBe(string part, string name) =>
        Same(part, name) || (part.AsSpan().IndexOfAny("*?[{") >= 0 && GlobRegex(part).IsMatch(name));

    private static Regex GlobRegex(string glob)
    {
        var pattern = new System.Text.StringBuilder("^");
        var braces = 0;
        foreach (var c in glob)
        {
            switch (c)
            {
                case '*': pattern.Append(".*"); break;
                case '?': pattern.Append('.'); break;
                case '{': braces++; pattern.Append("(?:"); break;
                case '}' when braces > 0: braces--; pattern.Append(')'); break;
                case ',' when braces > 0: pattern.Append('|'); break;
                case '[' or ']': pattern.Append(".*"); break;
                default: pattern.Append(Regex.Escape(c.ToString())); break;
            }
        }

        pattern.Append(')', braces).Append('$');
        return new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
