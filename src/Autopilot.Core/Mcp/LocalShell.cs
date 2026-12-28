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
    /// With <c>--package</c> the first plain word, before or after <c>--</c>, is a command for npm's shell (<see cref="IsPlainCommand"/>).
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

        string? command = null;
        var packaged = false;
        for (var i = 1; i < rest.Count; i++)
        {
            var arg = rest[i];
            if (arg == "--")
            {
                command ??= i + 1 < rest.Count ? rest[i + 1] : null;
                break;
            }

            if (arg.StartsWith("--package=", StringComparison.Ordinal))
            {
                if (!IsRegistryName(arg["--package=".Length..]))
                {
                    return false;
                }

                packaged = true;
                continue;
            }

            if (arg == "--package")
            {
                if (i + 1 >= rest.Count || !IsRegistryName(rest[i + 1]))
                {
                    return false;
                }

                packaged = true;
                i++;
                continue;
            }

            if (arg.Contains("${", StringComparison.Ordinal) || arg.Any(char.IsWhiteSpace) || (arg.StartsWith('-') && !NpmFlags.Contains(arg)))
            {
                return false;
            }

            if (!arg.StartsWith('-'))
            {
                command ??= arg;
            }
        }

        return command is not null && (!packaged || IsPlainCommand(command));
    }

    /// <summary>A name with no path, URL or assignment in it. It does not end with a dot, which Windows drops from a file name.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9_-])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();

    /// <summary>
    /// Words that are not a program's name: those a shell runs itself and that run what follows them, and <c>true</c>, <c>false</c>
    /// and <c>null</c>, which npm can read as the value of the option before them, so that the next word is the command.
    /// </summary>
    private static readonly HashSet<string> NotCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "builtin", "call", "command", "coproc", "eval", "exec", "for", "if", "source", "start", "time", "trap", "true", "false", "null",
    };

    /// <summary>True when the command of <c>npm exec --package</c> is a plain program name that is not judged when started directly (ADR 0304).</summary>
    private static bool IsPlainCommand(string command)
    {
        if (!PlainName().IsMatch(command) || NotCommands.Contains(command))
        {
            return false;
        }

        var name = NameOf(command);
        return !(Launchers.Contains(name) || VersionedInterpreter().IsMatch(name) || LocalMcpFile.Interpreters.Contains(name)
            || PosixShells.Contains(name) || name.ToLowerInvariant() is "cmd" or "pwsh" or "powershell" or "npm" or "npx" or "bun");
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

    private static readonly HashSet<string> ContainerFlags = new(StringComparer.Ordinal)
    {
        "--rm", "--init", "--privileged", "--read-only", "--detach", "--interactive", "--tty", "--sig-proxy", "--no-healthcheck", "-P", "--publish-all",
    };

    /// <summary>The options of <c>docker run</c> and <c>podman run</c> whose value is the next argument, or follows an "=".</summary>
    private static readonly HashSet<string> ContainerValueOptions = new(StringComparer.Ordinal)
    {
        "-v", "--volume", "--mount", "--env-file", "-e", "--env", "--name", "-w", "--workdir", "-p", "--publish", "-u", "--user", "-l", "--label",
        "--label-file", "--network", "--net", "-h", "--hostname", "--entrypoint", "--platform", "--pull", "-m", "--memory", "--cpus", "--add-host",
        "--device", "--dns", "--restart", "--cap-add", "--cap-drop", "--security-opt", "--tmpfs", "--shm-size", "--log-driver", "--log-opt",
        "--ulimit", "--group-add", "--expose", "--link", "--pid", "--ipc", "--uts", "--userns", "--runtime", "--cidfile", "--stop-signal",
        "--stop-timeout", "--annotation", "--cgroupns", "--gpus",
    };

    /// <summary>The transports that podman accepts before an image; several name a file or folder of the current folder.</summary>
    private static readonly HashSet<string> ImageTransports = new(StringComparer.OrdinalIgnoreCase)
    {
        "dir", "docker", "docker-archive", "docker-daemon", "oci", "oci-archive", "containers-storage", "ostree", "sif", "tarball",
    };

    /// <summary>True when what is before the first colon is a transport, also where it would read as a host and a port.</summary>
    public static bool HasImageTransport(string value) =>
        value.IndexOf(':', StringComparison.Ordinal) is var colon && colon > 0 && ImageTransports.Contains(value[..colon]);

    /// <summary>True for an image reference of a registry: <c>[host[:port]/]component[/component…][:tag][@algorithm:hex]</c>.</summary>
    public static bool IsRegistryImage(string value) => RegistryImage().IsMatch(value);

    // A component is lower-case letters and digits with single ".", "_", "__" or dashes between them; only the host may have upper case.
    [GeneratedRegex(@"^(?:[A-Za-z0-9]+(?:(?:\.|-+)[A-Za-z0-9]+)*(?::[0-9]+)?/)?"
        + @"[a-z0-9]+(?:(?:\.|__?|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:\.|__?|-+)[a-z0-9]+)*)*"
        + @"(?::[A-Za-z0-9_][A-Za-z0-9_.\-]{0,127})?(?:@[a-z][a-z0-9]*(?:[+._\-][a-z0-9]+)*:[a-f0-9]{32,})?\z")]
    private static partial Regex RegistryImage();

    /// <summary>
    /// For <c>docker run</c> and <c>podman run</c> (ADR 0305): the index in <paramref name="args"/> of the first argument that is not an
    /// option nor the value of one, which is the image; -1 for any other command, or when an option is not known (its value could be
    /// taken for the image). <paramref name="command"/> is the command as the file writes it: a bare name or a full path, and only
    /// <c>docker</c> or <c>podman</c>, with <c>.exe</c> or without. The caller still judges the image's text.
    /// </summary>
    public static int ContainerImageIndex(string command, IReadOnlyList<string> args)
    {
        var name = command[(command.LastIndexOfAny(['/', '\\']) + 1)..];
        name = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (!(name.Equals("docker", StringComparison.OrdinalIgnoreCase) || name.Equals("podman", StringComparison.OrdinalIgnoreCase))
            || args.Count == 0 || args[0] != "run")
        {
            return -1;
        }

        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                return i + 1 < args.Count ? i + 1 : -1;
            }

            if (!arg.StartsWith('-'))
            {
                return i;
            }

            var option = arg.Contains('=', StringComparison.Ordinal) ? arg[..arg.IndexOf('=', StringComparison.Ordinal)] : arg;
            if (ContainerValueOptions.Contains(option))
            {
                i += option == arg ? 1 : 0;
            }
            else if (!(ContainerFlags.Contains(arg) || (arg.Length > 1 && arg[1] != '-' && arg.Skip(1).All(c => c is 'i' or 't' or 'd'))))
            {
                return -1;
            }
        }

        return -1;
    }

    private static bool IsFile(string value) => Path.IsPathFullyQualified(value) && File.Exists(value);
}
