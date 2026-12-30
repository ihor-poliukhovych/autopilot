using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Process;

namespace Autopilot.Core.Git;

/// <summary>
/// The owner's global git settings as a file of their own (ADR 0326). A commit that runs hooks starts with a fake profile
/// folder, so git would not find <c>~/.gitconfig</c>; this file is passed by <c>GIT_CONFIG_GLOBAL</c> instead. Entries that carry a
/// credential (headers, credential helpers, a user name and password in a URL) are left out, so a hook cannot read them
/// with <c>git config --list</c>.
/// </summary>
public static partial class GlobalGitConfig
{
    private static readonly ConcurrentDictionary<string, Task<string>> Written = new(StringComparer.Ordinal);

    /// <summary>Reads the global settings through <c>git config --list -z</c>. A line end is never part of a key.</summary>
    public static IReadOnlyList<KeyValuePair<string, string?>> Parse(string listZ)
    {
        var entries = new List<KeyValuePair<string, string?>>();
        foreach (var record in listZ.Split('\0'))
        {
            // The runner appends a line end to its output (a CRLF on Windows): a record of white space only is no entry.
            if (string.IsNullOrWhiteSpace(record))
            {
                continue;
            }

            var cut = record.IndexOf('\n', StringComparison.Ordinal);
            var key = (cut < 0 ? record : record[..cut]).Trim();
            if (key.Length == 0)
            {
                continue;
            }

            entries.Add(new KeyValuePair<string, string?>(key, cut < 0 ? null : record[(cut + 1)..]));
        }

        return entries;
    }

    /// <summary>True for an entry that must not reach a hook: it can hold a token, a password or a pointer to one.</summary>
    public static bool IsSecret(string key, string? value) =>
        SecretKey().IsMatch(key)
        || (key.StartsWith("url.", StringComparison.OrdinalIgnoreCase) && key.Contains('@', StringComparison.Ordinal))
        || (value is not null && UrlWithUser().IsMatch(value));

    /// <summary>The text of a git config file for the entries, without the secret ones.</summary>
    public static string Render(IEnumerable<KeyValuePair<string, string?>> entries)
    {
        var text = new StringBuilder();
        foreach (var (key, value) in entries)
        {
            var first = key.IndexOf('.', StringComparison.Ordinal);
            var last = key.LastIndexOf('.');
            if (first <= 0 || last == key.Length - 1 || IsSecret(key, value))
            {
                continue;
            }

            var section = key[..first];
            var name = key[(last + 1)..];
            text.Append('[').Append(section);
            if (last > first)
            {
                text.Append(" \"").Append(key[(first + 1)..last].Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }

            text.Append("]\n\t").Append(name);
            if (value is not null)
            {
                text.Append(" = \"").Append(Escape(value)).Append('"');
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    /// <summary>
    /// The path of the file with the owner's global settings, written once for a profile folder. Throws a <see cref="GitException"/>
    /// when git cannot read them, so a commit never runs silently without the owner's settings; a missing global file is
    /// an empty configuration.
    /// </summary>
    public static Task<string> PathAsync(CancellationToken ct = default)
    {
        var key = string.Join('\n',
            Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL"), Environment.GetEnvironmentVariable("HOME"),
            Environment.GetEnvironmentVariable("USERPROFILE"), Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        var task = Written.GetOrAdd(key, _ => WriteAsync(CancellationToken.None));
        if (task.IsFaulted)
        {
            Written.TryRemove(key, out _);
        }

        return task.WaitAsync(ct);
    }

    private static async Task<string> WriteAsync(CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(
            "git", ["config", "--global", "--list", "-z"], Path.GetTempPath(), TimeSpan.FromMinutes(1),
            new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" }, ct).ConfigureAwait(false);
        if (!result.Succeeded && !result.StandardError.Contains("No such file", StringComparison.OrdinalIgnoreCase)
            && !result.StandardError.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
        {
            throw new GitException($"git could not read the global settings (exit code {result.ExitCode}): {result.StandardError.Trim()}");
        }

        var folder = Path.Combine(Path.GetTempPath(), "autopilot-gitconfig");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".gitconfig");
        await File.WriteAllTextAsync(file, Render(Parse(result.Succeeded ? result.StandardOutput : string.Empty)), new UTF8Encoding(false), ct).ConfigureAwait(false);
        return file;
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);

    [GeneratedRegex(@"extraheader|password|token|secret|sslkey|proxyauth|^credential\.|^include\.|^includeif\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKey();

    [GeneratedRegex(@"://[^/\s@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlWithUser();
}
