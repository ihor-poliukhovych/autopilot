using System.Text;
using Autopilot.Core.Process;

namespace Autopilot.Core.Git;

/// <summary>
/// The owner's global git settings for a call that runs with a fake profile. Git reads <c>~/.gitconfig</c> and the XDG file
/// from <c>$HOME</c>, and expands <c>~/</c> in a path value from it, so a fake <c>$HOME</c> would lose all of that. The settings
/// are read once with the real environment (both files, includes followed, <c>~/</c> expanded) and written to one file in a
/// private folder, which <c>GIT_CONFIG_GLOBAL</c> then names. The caller deletes the folder.
/// </summary>
internal static class GlobalGitConfig
{
    /// <summary>The folder that holds the file named <c>config</c>, or null when the owner has no global settings.</summary>
    public static async Task<string?> WriteAsync(string workingDirectory, TimeSpan timeout, CancellationToken ct)
    {
        // Not --global: with both files present that option may read only one of them. The scope lists tell the global ones apart.
        var read = await ProcessRunner.RunAsync("git", ["config", "--list", "--includes", "--show-scope", "-z"], workingDirectory, timeout,
            new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" }, ct).ConfigureAwait(false);
        if (!read.Succeeded || read.StandardOutput.Length == 0)
        {
            return null;
        }

        var home = Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } h ? h : Environment.GetEnvironmentVariable("USERPROFILE");
        var text = Render(read.StandardOutput, home);
        var folder = Directory.CreateTempSubdirectory("autopilot-gitconfig-").FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "config"), text, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return folder;
    }

    /// <summary>Turns the NUL-separated <c>scope TAB key NEWLINE value</c> list of <c>git config --list --show-scope -z</c> into a config file of its global entries.</summary>
    internal static string Render(string list, string? home)
    {
        var builder = new StringBuilder();
        foreach (var (scope, key, value) in Parse(list))
        {
            if (scope != "global")
            {
                continue;
            }

            var firstDot = key.IndexOf('.');
            var lastDot = key.LastIndexOf('.');
            if (firstDot <= 0 || lastDot == key.Length - 1)
            {
                continue;
            }

            var section = key[..firstDot];
            var name = key[(lastDot + 1)..];
            var subsection = lastDot > firstDot ? key[(firstDot + 1)..lastDot] : null;

            // The settings an include brings are already in the list, so the include lines themselves are left out.
            if (name.Equals("path", StringComparison.OrdinalIgnoreCase)
                && (section.Equals("include", StringComparison.OrdinalIgnoreCase) || section.Equals("includeif", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            builder.Append('[').Append(section);
            if (subsection is not null)
            {
                builder.Append(" \"").Append(subsection.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }

            builder.Append("]\n\t").Append(name);
            if (value is not null)
            {
                builder.Append(" = \"").Append(Escape(ExpandHome(value, home))).Append('"');
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }

    // An entry is the scope, a TAB or NUL, the key, then NEWLINE and the value (no NEWLINE when the key has no value), then NUL.
    private static IEnumerable<(string Scope, string Key, string? Value)> Parse(string list)
    {
        var i = 0;
        while (i < list.Length)
        {
            var scopeEnd = list.IndexOfAny(['\t', '\0'], i);
            if (scopeEnd < 0)
            {
                yield break;
            }

            var scope = list[i..scopeEnd];
            i = scopeEnd + 1;
            var keyEnd = list.IndexOfAny(['\n', '\0'], i);
            if (keyEnd < 0)
            {
                keyEnd = list.Length;
            }

            var key = list[i..keyEnd];
            string? value = null;
            if (keyEnd < list.Length && list[keyEnd] == '\n')
            {
                var valueEnd = list.IndexOf('\0', keyEnd + 1);
                if (valueEnd < 0)
                {
                    valueEnd = list.Length;
                }

                value = list[(keyEnd + 1)..valueEnd];
                i = valueEnd + 1;
            }
            else
            {
                i = keyEnd + 1;
            }

            yield return (scope, key, value);
        }
    }

    private static string ExpandHome(string value, string? home)
    {
        if (string.IsNullOrEmpty(home))
        {
            return value;
        }

        if (value == "~")
        {
            return home;
        }

        return value.StartsWith("~/", StringComparison.Ordinal) ? home.TrimEnd('/', '\\') + value[1..] : value;
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);
}
