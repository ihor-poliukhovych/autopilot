using Autopilot.Core.Config;

namespace Autopilot.Cli.Commands;

public static partial class DoctorCommand
{
    /// <summary>Name of the doctor line about raw API commands in the roles' allowedCommands.</summary>
    public const string RawApiCheckName = "raw api commands";

    /// <summary>Name of the doctor line about an allowed command whose program is not on PATH.</summary>
    public const string AllowedCommandsOnPathName = "allowed commands";

    /// <summary>Commands that call an API directly; agents must use the registry tools instead.</summary>
    public static IReadOnlyList<string> RawApiCommands { get; } =
        ["az", "gh", "curl", "wget", "Invoke-RestMethod", "irm", "Invoke-WebRequest", "iwr"];

    /// <summary>Programs the shell itself provides; they are never looked up on PATH.</summary>
    private static readonly HashSet<string> ShellBuiltIns = new(StringComparer.OrdinalIgnoreCase)
    {
        "echo", "cd", "dir", "type", "set", "pwd", "ls", "cat", "cls", "copy", "move", "del", "rd", "md", "mkdir", "rmdir",
        "ren", "rename", "true", "false", "test", "exit", "pushd", "popd", "where", "findstr", "more", "sort", "tree",
        "Get-ChildItem", "Get-Content", "Get-Location", "Set-Location", "Write-Output", "Select-String",
    };

    /// <summary>
    /// Warns when roles.triage, roles.implementer or roles.reviewer may run a command that calls an API directly
    /// (az, gh, curl, wget, Invoke-RestMethod, irm, Invoke-WebRequest, iwr), naming each role and entry.
    /// </summary>
    public static CheckResult RawApiCommandsCheck(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var roles = new (string Name, RoleConfig Role)[]
        {
            ("roles.triage", config.Roles.Triage),
            ("roles.implementer", config.Roles.Implementer),
            ("roles.reviewer", config.Roles.Reviewer),
        };
        var offending = roles
            .SelectMany(r => r.Role.AllowedCommands.Where(IsRawApiCommand).Select(entry => $"{r.Name}: \"{entry}\""))
            .ToList();
        return offending.Count == 0
            ? new CheckResult(CheckStatus.Ok, RawApiCheckName, "no role may run az, gh, curl, wget or a PowerShell web request")
            : new CheckResult(CheckStatus.Warn, RawApiCheckName,
                $"allowedCommands let agents call an API directly: {string.Join(", ", offending)}",
                "Remove these commands from allowedCommands in .autopilot/autopilot.json; agents must use the registry tools, never call an API themselves.");
    }

    /// <summary>
    /// True when the command's program is a raw API command: ignoring case, a path in front and a trailing .exe,
    /// for example "curl", "CURL.EXE", "gh pr list" or "C:\tools\curl.exe -s".
    /// </summary>
    public static bool IsRawApiCommand(string? entry)
    {
        var program = ProgramOf(entry);
        if (program is null)
        {
            return false;
        }

        program = program[(program.LastIndexOfAny(['/', '\\']) + 1)..];
        if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            program = program[..^4];
        }

        return RawApiCommands.Contains(program, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Warns when the program (first word) of a roles.implementer.allowedCommands entry is not found on PATH, naming the entry.
    /// Shell built-ins and entries given with a path are not looked up. Null when there is nothing to warn about.
    /// </summary>
    public static CheckResult? AllowedCommandsOnPathCheck(AutopilotConfig config, Func<string, bool>? onPath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        onPath ??= IsProgramOnPath;
        var missing = config.Roles.Implementer.AllowedCommands
            .Where(e => ProgramOf(e) is { } p
                && !ShellBuiltIns.Contains(p)
                && p.IndexOfAny(['/', '\\']) < 0
                && !onPath(p))
            .Select(e => $"\"{e.Trim()}\"")
            .ToList();
        return missing.Count == 0
            ? null
            : new CheckResult(CheckStatus.Warn, AllowedCommandsOnPathName,
                $"roles.implementer.allowedCommands names a program that is not on PATH: {string.Join(", ", missing)}; the shell hook allows the entry but the command would not start",
                "Install the program or put its folder on PATH, or remove the entry from roles.implementer.allowedCommands in .autopilot/autopilot.json.");
    }

    private static string? ProgramOf(string? entry)
    {
        var trimmed = (entry ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0].Trim('"', '\'');
    }

    private static bool IsProgramOnPath(string program)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions.Append(string.Empty))
            {
                try
                {
                    if (File.Exists(Path.Combine(dir.Trim('"'), program + ext)))
                    {
                        return true;
                    }
                }
                catch (ArgumentException)
                {
                    // An invalid folder on PATH.
                }
            }
        }

        return false;
    }
}
