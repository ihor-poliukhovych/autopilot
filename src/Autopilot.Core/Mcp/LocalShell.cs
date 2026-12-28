using System.Text.RegularExpressions;

namespace Autopilot.Core.Mcp;

/// <summary>
/// A shell as the command of a server of the project's own <c>.mcp.json</c> (ADR 0280) looks up what it is given in the current
/// folder, which is the agent's worktree. It is kept only when what it runs is the full path of a file that exists. Other launchers that
/// look there cannot be checked and are never kept (<see cref="IsUncheckedLauncher"/>).
/// </summary>
internal static partial class LocalShell
{
    private static readonly HashSet<string> Launchers = new(StringComparer.OrdinalIgnoreCase) { "env", "wsl", "busybox", "fish", "deno", "tsx" };

    /// <summary>The options of <c>npm</c>, all without a value, that <c>exec</c> may have.</summary>
    private static readonly HashSet<string> NpmFlags = new(StringComparer.Ordinal) { "-y", "--yes", "--no", "-s", "--silent", "-q", "--quiet", "--offline", "--prefer-offline" };

    private static readonly string[] ProgramExtensions = [".exe", ".cmd", ".bat", ".com"];

    /// <summary>An interpreter with a version in its name, such as <c>python3.12</c> or <c>node22</c>; <c>python3</c> is checked as <c>python</c> is.</summary>
    [GeneratedRegex(@"^(?!python3$)(?:python|pythonw|pypy|py|node|nodejs|ruby|php|perl)-?\d+(?:\.\d+)*t?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionedInterpreter();

    /// <summary>True when the command starts something from the current folder that Autopilot cannot check. <paramref name="args"/> are as written.</summary>
    public static bool IsUncheckedLauncher(string command, IReadOnlyList<string> args)
    {
        var name = NameOf(command);
        if (Launchers.Contains(name) || VersionedInterpreter().IsMatch(name))
        {
            return true;
        }

        if (name.Equals("npm", StringComparison.OrdinalIgnoreCase))
        {
            return !IsSafeNpm(args);
        }

        // Bun reads the bunfig.toml of the current folder before it runs a file or a script, so only these two forms are kept.
        return name.Equals("bun", StringComparison.OrdinalIgnoreCase) && !(IsVersion(args) || (args.Count > 0 && args[0] == "x"));
    }

    /// <summary>
    /// The forms of <c>npm</c> that run no script of the current folder's <c>package.json</c>: its version, and <c>exec</c> of a named
    /// package (as <c>npx</c> does). Before <c>--</c> only the options of <see cref="NpmFlags"/> and plain words are taken, because npm
    /// reads an option wherever it stands, in short and joined forms too; the package's own options go after <c>--</c>.
    /// </summary>
    private static bool IsSafeNpm(IReadOnlyList<string> args)
    {
        if (IsVersion(args))
        {
            return true;
        }

        var rest = args.SkipWhile(NpmFlags.Contains).ToList();
        if (rest.Count == 0 || rest[0] is not ("exec" or "x"))
        {
            return false;
        }

        var named = false;
        for (var i = 1; i < rest.Count; i++)
        {
            var arg = rest[i];
            if (arg == "--")
            {
                return named || i + 1 < rest.Count;
            }

            if (arg.StartsWith("--package=", StringComparison.Ordinal))
            {
                if (!IsRegistryName(arg["--package=".Length..]))
                {
                    return false;
                }

                continue;
            }

            if (arg == "--package")
            {
                if (i + 1 >= rest.Count || !IsRegistryName(rest[i + 1]))
                {
                    return false;
                }

                i++;
                continue;
            }

            if (arg.Contains("${", StringComparison.Ordinal) || arg.Any(char.IsWhiteSpace) || (arg.StartsWith('-') && !NpmFlags.Contains(arg)))
            {
                return false;
            }

            named |= !arg.StartsWith('-');
        }

        return named;
    }

    /// <summary>A registry package: <c>name</c> or <c>@scope/name</c> with an optional <c>@version</c>; no path, URL, git, file or tarball value (ADR 0304).</summary>
    /// <remarks>ASCII ranges without <c>IgnoreCase</c>, which also matches other letters; <c>\z</c>, as <c>$</c> matches before a final line break.</remarks>
    [GeneratedRegex(@"^(?:@[A-Za-z0-9][A-Za-z0-9._~-]*/)?[A-Za-z0-9][A-Za-z0-9._~-]*(?:@(?!\.)[A-Za-z0-9._^~*+-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryName();

    private static bool IsRegistryName(string value) =>
        RegistryName().IsMatch(value) && !new[] { ".tgz", ".tar", ".gz", ".zip" }.Any(e => value.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static bool IsVersion(IReadOnlyList<string> args) => args.Count == 1 && args[0] is "--version" or "-v";

    /// <summary>True when the command is <c>npm exec</c> or <c>npm x</c>, for which a left-out server says how to write it.</summary>
    public static bool IsNpmExec(string command, IReadOnlyList<string> args) =>
        NameOf(command).Equals("npm", StringComparison.OrdinalIgnoreCase) && args.SkipWhile(NpmFlags.Contains).FirstOrDefault() is "exec" or "x";

    private static string NameOf(string command)
    {
        var name = command[(command.LastIndexOfAny(['/', '\\']) + 1)..];
        var extension = ProgramExtensions.FirstOrDefault(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        return extension is null ? name : name[..^extension.Length];
    }

    private static readonly HashSet<string> PosixShells = new(StringComparer.OrdinalIgnoreCase) { "bash", "sh", "zsh", "dash" };

    private static readonly HashSet<string> PosixOptions = new(StringComparer.Ordinal) { "-c", "-e", "-u", "-l", "--login", "--noprofile", "--norc" };

    private static readonly HashSet<string> CmdSwitches = new(StringComparer.OrdinalIgnoreCase) { "/d", "/s", "/q" };

    private static readonly HashSet<string> PowerShellSwitches = new(StringComparer.OrdinalIgnoreCase) { "-NoProfile", "-NonInteractive", "-NoLogo" };

    /// <summary>True when the command is a shell and what it runs is not a full path that exists.</summary>
    public static bool RunsTheWorktree(string command, IReadOnlyList<string> args)
    {
        var name = NameOf(command);
        var i = 0;
        if (name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            while (i < args.Count && CmdSwitches.Contains(args[i]))
            {
                i++;
            }

            // cmd reads the rest of the line as commands, so no part of it may chain another one.
            return !(i + 1 < args.Count && (args[i].Equals("/c", StringComparison.OrdinalIgnoreCase) || args[i].Equals("/k", StringComparison.OrdinalIgnoreCase))
                && IsFile(args[i + 1]) && !args.Skip(i + 1).Any(a => a.AsSpan().IndexOfAny("&|<>^%!\r\n") >= 0));
        }

        if (PosixShells.Contains(name))
        {
            var text = false;
            for (; i < args.Count && PosixOptions.Contains(args[i]); i++)
            {
                text |= args[i] == "-c";
            }

            // After -c the argument is shell text, so it must be the path and nothing else.
            return !(i < args.Count && IsFile(args[i]) && !(text && args[i].AsSpan().IndexOfAny(";&|<>$`()\r\n") >= 0));
        }

        if (name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) || name.Equals("powershell", StringComparison.OrdinalIgnoreCase))
        {
            while (i < args.Count)
            {
                if (PowerShellSwitches.Contains(args[i]))
                {
                    i++;
                }
                else if (args[i].Equals("-ExecutionPolicy", StringComparison.OrdinalIgnoreCase))
                {
                    i += 2;
                }
                else
                {
                    break;
                }
            }

            // Only -File: what follows -Command, or no option at all, can be code.
            return !(i + 1 < args.Count && args[i].Equals("-File", StringComparison.OrdinalIgnoreCase) && IsFile(args[i + 1]));
        }

        return false;
    }

    private static bool IsFile(string value) => Path.IsPathFullyQualified(value) && File.Exists(value);
}
