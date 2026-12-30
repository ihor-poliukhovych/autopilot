using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Process;

namespace Autopilot.Core.Git;

/// <summary>
/// The owner's global git settings as a file of their own (ADR 0327). A commit that runs hooks starts with a fake profile
/// folder, so git would not find <c>~/.gitconfig</c>; this file is passed by <c>GIT_CONFIG_GLOBAL</c> instead. It is read with
/// <c>git config --file &lt;file&gt; --list --includes</c> for each global file (<c>$XDG_CONFIG_HOME/git/config</c> and
/// <c>~/.gitconfig</c>), so both count and an included file is already expanded into it. A path setting that starts with <c>~/</c>
/// (<c>core.hooksPath</c>, <c>core.excludesFile</c>) is written with the owner's real home folder, because the hook's
/// <c>HOME</c> is the fake one. Entries that carry a credential (headers, credential helpers, a user name and password in a
/// URL) are left out, so a hook cannot read them with <c>git config --list</c>. The file is made for one call and deleted
/// after it: no fixed name, no cache that a temp cleanup can empty.
/// </summary>
public static partial class GlobalGitConfig
{
    private static readonly HashSet<string> PathKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "core.hookspath", "core.excludesfile", "core.attributesfile", "commit.template", "init.templatedir", "http.sslcainfo",
    };

    /// <summary>A global settings file for one call. Dispose deletes it.</summary>
    public sealed class Handle(string path) : IDisposable
    {
        public string Path { get; } = path;

        public void Dispose()
        {
            try
            {
                File.Delete(Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A small file in the temp folder; the system's cleanup takes it.
            }
        }
    }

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

    /// <summary>
    /// True for an entry that must not reach a hook: it can hold a token, a password or a pointer to one. Only the last part of
    /// the key (the variable name) and the <c>credential</c> section count, so the <c>secrets</c> section of git-secrets
    /// (<c>secrets.patterns</c>, <c>secrets.providers</c>, <c>secrets.allowed</c>) is kept.
    /// </summary>
    public static bool IsSecret(string key, string? value)
    {
        var last = key.LastIndexOf('.');
        var name = last < 0 ? key : key[(last + 1)..];
        return SecretName().IsMatch(name)
            || key.StartsWith("credential.", StringComparison.OrdinalIgnoreCase)
            || (key.StartsWith("url.", StringComparison.OrdinalIgnoreCase) && key.Contains('@', StringComparison.Ordinal))
            || (value is not null && !key.StartsWith("secrets.", StringComparison.OrdinalIgnoreCase) && UrlWithUser().IsMatch(value));
    }

    /// <summary>
    /// A value of a path setting with a leading <c>~/</c> written with <paramref name="home"/>; every other value as it is.
    /// </summary>
    public static string? ExpandHome(string key, string? value, string? home)
    {
        if (value is null || string.IsNullOrEmpty(home) || !PathKeys.Contains(key))
        {
            return value;
        }

        if (value == "~")
        {
            return home.Replace('\\', '/');
        }

        return value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal)
            ? home.Replace('\\', '/').TrimEnd('/') + "/" + value[2..]
            : value;
    }

    /// <summary>The text of a git config file for the entries, without the secret ones and without <c>include</c> lines.</summary>
    public static string Render(IEnumerable<KeyValuePair<string, string?>> entries, string? home = null)
    {
        var text = new StringBuilder();
        foreach (var (key, rawValue) in entries)
        {
            var first = key.IndexOf('.', StringComparison.Ordinal);
            var last = key.LastIndexOf('.');
            var value = ExpandHome(key, rawValue, home);
            // The included files are already part of the list (--includes), so the include lines would only make git read them twice.
            if (first <= 0 || last == key.Length - 1 || IsSecret(key, value) || IncludeKey().IsMatch(key))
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
    /// Writes a file with the owner's global settings for one call in <paramref name="workingDirectory"/> (an <c>includeIf</c>
    /// condition looks at that repository). Throws a <see cref="GitException"/> when git cannot read them, so a commit never
    /// runs silently without the owner's settings; a missing global file is an empty configuration.
    /// </summary>
    public static async Task<Handle> CreateAsync(string workingDirectory, CancellationToken ct = default, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var readEnvironment = new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" };
        foreach (var (key, value) in environment ?? new Dictionary<string, string?>())
        {
            readEnvironment[key] = value;
        }

        string? Variable(string name) =>
            readEnvironment.TryGetValue(name, out var set) ? set : Environment.GetEnvironmentVariable(name);

        var home = GitExecutable.HomeFolder(Variable);
        var entries = new List<KeyValuePair<string, string?>>();
        foreach (var source in GlobalFiles(Variable("GIT_CONFIG_GLOBAL"), Variable("XDG_CONFIG_HOME"), home))
        {
            // "git config --global --list" reads only one of the two files, so each is read on its own, as git does for a command.
            var result = await ProcessRunner.RunAsync(
                "git", ["config", "--file", source, "--list", "--includes", "-z"], workingDirectory, TimeSpan.FromMinutes(1), readEnvironment, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new GitException($"git could not read the global settings in {source} (exit code {result.ExitCode}): {result.StandardError.Trim()}");
            }

            entries.AddRange(Parse(result.StandardOutput));
        }

        var text = Render(entries, home);

        // A random name made with CreateNew in the user's own temp folder, readable by the owner only: a second user of the
        // machine never meets a file of the first, and a name nobody can guess cannot be planted.
        var file = Path.Combine(Path.GetTempPath(), "autopilot-gitconfig-" + Guid.NewGuid().ToString("N") + ".gitconfig");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(file, options);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(new UTF8Encoding(false).GetBytes(text), ct).ConfigureAwait(false);
        }

        return new Handle(file);
    }

    /// <summary>
    /// The global files git reads, in its order (a later one wins): <c>$XDG_CONFIG_HOME/git/config</c> (default
    /// <c>~/.config/git/config</c>), then <c>~/.gitconfig</c>. <c>GIT_CONFIG_GLOBAL</c> replaces both. Files that do not exist are left out.
    /// </summary>
    public static IReadOnlyList<string> GlobalFiles(string? configGlobal, string? xdgConfigHome, string? home)
    {
        IEnumerable<string> candidates;
        if (!string.IsNullOrEmpty(configGlobal))
        {
            candidates = [configGlobal];
        }
        else
        {
            var xdg = !string.IsNullOrEmpty(xdgConfigHome) ? xdgConfigHome : string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".config");
            candidates =
            [
                .. xdg is null ? [] : new[] { Path.Combine(xdg, "git", "config") },
                .. string.IsNullOrEmpty(home) ? [] : new[] { Path.Combine(home, ".gitconfig") },
            ];
        }

        return [.. candidates.Where(File.Exists)];
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);

    [GeneratedRegex(@"extraheader|password|token|secret|sslkey|proxyauth", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"^(include|includeif)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IncludeKey();

    [GeneratedRegex(@"://[^/\s@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlWithUser();
}
