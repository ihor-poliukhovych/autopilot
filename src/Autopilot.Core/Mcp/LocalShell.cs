namespace Autopilot.Core.Mcp;

/// <summary>
/// A shell as the command of a server of the project's own <c>.mcp.json</c> (ADR 0280) looks up what it is given in the current
/// folder, which is the agent's worktree. It is kept only when what it runs is the full path of a file that exists.
/// </summary>
internal static class LocalShell
{
    private static readonly HashSet<string> PosixShells = new(StringComparer.OrdinalIgnoreCase) { "bash", "sh", "zsh", "dash" };

    private static readonly HashSet<string> PosixOptions = new(StringComparer.Ordinal) { "-c", "-e", "-u", "-l", "--login", "--noprofile", "--norc" };

    private static readonly HashSet<string> CmdSwitches = new(StringComparer.OrdinalIgnoreCase) { "/d", "/s", "/q" };

    private static readonly HashSet<string> PowerShellSwitches = new(StringComparer.OrdinalIgnoreCase) { "-NoProfile", "-NonInteractive", "-NoLogo" };

    /// <summary>True when the command is a shell and what it runs is not a full path that exists.</summary>
    public static bool RunsTheWorktree(string command, IReadOnlyList<string> args)
    {
        var name = command[(command.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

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
