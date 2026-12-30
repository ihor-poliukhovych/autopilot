using System.Diagnostics;
using System.Security;

namespace Autopilot.Cli.Commands;

/// <summary>Which system starts the UI at sign-in.</summary>
public enum AutostartSystem
{
    /// <summary>A script in the Startup folder of the user (no administrator rights).</summary>
    WindowsStartup,

    /// <summary>A systemd user unit, restarted on failure.</summary>
    SystemdUser,

    /// <summary>A launchd agent, kept alive.</summary>
    Launchd,
}

/// <summary>The file to write and the commands that switch it on and off.</summary>
public sealed record AutostartPlan(AutostartSystem System, string FilePath, string Content, IReadOnlyList<string[]> Activate, IReadOnlyList<string[]> Deactivate);

/// <summary>Per-user autostart of <c>autopilot ui --no-open</c>. Nothing here needs administrator rights.</summary>
public static class UiAutostart
{
    public const string Name = "autopilot-ui";

    private const string Unit = Name + ".service";

    public static AutostartSystem Current() =>
        OperatingSystem.IsWindows() ? AutostartSystem.WindowsStartup
        : OperatingSystem.IsMacOS() ? AutostartSystem.Launchd
        : AutostartSystem.SystemdUser;

    /// <param name="home">The user's home folder.</param>
    /// <param name="appData">The roaming application data folder (Windows only).</param>
    /// <param name="program">The program and its leading arguments, as for a scheduled run.</param>
    public static AutostartPlan Plan(AutostartSystem system, string home, string appData, (string File, IReadOnlyList<string> Arguments) program, string workspaceRoot, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var command = new List<string>([program.File, .. program.Arguments, "ui", "--no-open", "--workspace", workspaceRoot]);
        switch (system)
        {
            case AutostartSystem.WindowsStartup:
                {
                    var path = Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs", "Startup", "Autopilot UI.vbs");
                    // A script, not a .cmd, so no console window stays open. Quotes are doubled inside a VBScript string.
                    var line = string.Join(' ', command.Select(c => "\"\"" + c.Replace("\"", "\"\"\"\"", StringComparison.Ordinal) + "\"\""));
                    var content = "' Starts the Autopilot web UI when you sign in. Remove with: autopilot ui uninstall\r\n"
                        + $"CreateObject(\"WScript.Shell\").Run \"{line}\", 0, False\r\n";
                    return new AutostartPlan(system, path, content, [], []);
                }

            case AutostartSystem.SystemdUser:
                {
                    var path = Path.Combine(home, ".config", "systemd", "user", Unit);
                    var env = new System.Text.StringBuilder();
                    foreach (var name in Autopilot.Core.Scheduling.InstallEnvironment.Names)
                    {
                        if (environment is not null && environment.TryGetValue(name, out var value) && Autopilot.Core.Scheduling.InstallEnvironment.IsWritable(value))
                        {
                            var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal);
                            env.Append("Environment=\"").Append(name).Append('=').Append(escaped).Append("\"\n");
                        }
                    }

                    var content = $"""
                        [Unit]
                        Description=Autopilot web UI

                        [Service]
                        {env}ExecStart={string.Join(' ', command.Select(SystemdQuote))}
                        Restart=on-failure
                        RestartSec=5
                        KillMode=process

                        [Install]
                        WantedBy=default.target

                        """;
                    return new AutostartPlan(system, path, content,
                        [["systemctl", "--user", "daemon-reload"], ["systemctl", "--user", "enable", "--now", Unit]],
                        [["systemctl", "--user", "disable", "--now", Unit]]);
                }

            default:
                {
                    var path = Path.Combine(home, "Library", "LaunchAgents", "dev.autopilot.ui.plist");
                    var log = Path.Combine(workspaceRoot, "ui.log");
                    var arguments = string.Join(Environment.NewLine, command.Select(c => $"    <string>{SecurityElement.Escape(c)}</string>"));
                    var content = $"""
                        <?xml version="1.0" encoding="UTF-8"?>
                        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                        <plist version="1.0">
                        <dict>
                          <key>Label</key><string>dev.autopilot.ui</string>
                          <key>ProgramArguments</key>
                          <array>
                        {arguments}
                          </array>
                          <key>RunAtLoad</key><true/>
                          <key>KeepAlive</key><true/>
                          <key>StandardOutPath</key><string>{SecurityElement.Escape(log)}</string>
                          <key>StandardErrorPath</key><string>{SecurityElement.Escape(log)}</string>
                        </dict>
                        </plist>

                        """;
                    return new AutostartPlan(system, path, content, [["launchctl", "load", "-w", path]], [["launchctl", "unload", path]]);
                }
        }
    }

    /// <summary>True when the [Service] section of the unit has <c>KillMode=process</c>, so a stop or restart ends only the main process.</summary>
    public static bool KeepsChildren(string unitContent)
    {
        var inService = false;
        var keeps = false;
        foreach (var raw in unitContent.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inService = line == "[Service]";
                continue;
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (inService && eq > 0 && line[..eq].Trim() == "KillMode")
            {
                // systemd: the last assignment wins.
                keeps = line[(eq + 1)..].Trim() == "process";
            }
        }

        return keeps;
    }

    /// <summary>The doctor line about the installed systemd unit; null when there is nothing to say (other systems, no unit file).</summary>
    public static CheckResult? UnitCheck(AutostartSystem system, string home)
    {
        if (system != AutostartSystem.SystemdUser)
        {
            return null;
        }

        var path = Path.Combine(home, ".config", "systemd", "user", Unit);
        if (!File.Exists(path))
        {
            return null;
        }

        string text;
        try
        {
            // The drop-in files of autopilot-ui.service.d are applied after the main file, in file name order; the last KillMode wins.
            text = File.ReadAllText(path);
            var dropIns = path + ".d";
            if (Directory.Exists(dropIns))
            {
                foreach (var file in Directory.GetFiles(dropIns, "*.conf").Order(StringComparer.Ordinal))
                {
                    text += "\n" + File.ReadAllText(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CheckResult(CheckStatus.Warn, "ui unit", $"{path} cannot be read ({ex.Message}), so doctor cannot tell whether a restart ends the pool and jobs started from the UI");
        }

        if (KeepsChildren(text))
        {
            return new CheckResult(CheckStatus.Ok, "ui unit", $"{path} keeps the pool and jobs running on a restart");
        }

        if (KeepsChildren(File.ReadAllText(path)))
        {
            // The unit file is right, so `ui install` would not clear the warning: a drop-in overrides it.
            return new CheckResult(CheckStatus.Warn, "ui unit", $"{path} has KillMode=process, but a drop-in in {path}.d sets another KillMode, so a restart or stop of the unit also ends the pool and jobs started from the UI", $"remove the KillMode line from the files in {path}.d");
        }

        var workspace = WorkspaceOf(text);
        var fix = workspace is null ? "autopilot ui install" : $"autopilot ui install --workspace {ShellQuote(workspace)}";
        return new CheckResult(CheckStatus.Warn, "ui unit", $"{path} has no KillMode=process, so a restart or stop of the unit also ends the pool and jobs started from the UI", fix);
    }

    /// <summary>The value of <c>--workspace</c> in the ExecStart line of the unit, so the repair keeps the workspace the unit serves.</summary>
    internal static string? WorkspaceOf(string unitContent)
    {
        foreach (var raw in unitContent.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || line[..eq].Trim() != "ExecStart")
            {
                continue;
            }

            var words = SplitWords(line[(eq + 1)..]);
            var at = words.IndexOf("--workspace");
            if (at >= 0 && at + 1 < words.Count)
            {
                return words[at + 1];
            }
        }

        return null;
    }

    // The inverse of SystemdQuote: words separated by white space, a quoted word may hold spaces and backslash escapes.
    private static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var started = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted && c == '\\' && i + 1 < text.Length)
            {
                current.Append(text[++i]);
            }
            else if (c == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (started)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    started = false;
                }
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }

        if (started)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    // Single quotes: a POSIX shell takes everything inside literally, so &, ;, $ and backticks cannot break the pasted command.
    private static string ShellQuote(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or '+' or ':' or '=' or '@' or ',')
            ? value
            : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string SystemdQuote(string part) =>
        part.Length > 0 && part.All(c => !char.IsWhiteSpace(c) && c != '"' && c != '\\') ? part : "\"" + part.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// True when this process is the main process of the systemd unit. Such a UI is stopped and restarted through systemd:
    /// a killed one counts as a failure, so systemd starts it again next to the copy the caller starts.
    /// </summary>
    public static bool IsUnit(CliContext context, int pid) =>
        (context.AutostartSystem ?? Current()) == AutostartSystem.SystemdUser && (context.UnitMainPid ?? UnitMainPid)() == pid;

    /// <summary>Runs <c>systemctl --user</c> with this verb (<c>restart</c>, <c>stop</c>) on the unit.</summary>
    public static async Task<bool> UnitAsync(CliContext context, string verb) =>
        await (context.RunSystemCommand ?? RunAsync)(["systemctl", "--user", verb, Unit]).ConfigureAwait(false) == 0;

    /// <summary>A cron job has no XDG_RUNTIME_DIR, and without it <c>systemctl --user</c> does not find the user's systemd.</summary>
    public static void AddUserBus(IDictionary<string, string?> environment, string? runtimeFolder)
    {
        if (runtimeFolder is not null && (!environment.TryGetValue("XDG_RUNTIME_DIR", out var set) || string.IsNullOrEmpty(set)))
        {
            environment["XDG_RUNTIME_DIR"] = runtimeFolder;
        }
    }

    /// <summary>The runtime folder systemd makes for this user, <c>/run/user/uid</c>; null when there is none.</summary>
    private static string? OwnRuntimeFolder()
    {
        try
        {
            var uid = OperatingSystem.IsLinux()
                ? File.ReadLines("/proc/self/status").FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal))?.Split('\t', StringSplitOptions.TrimEntries).ElementAtOrDefault(1)
                : null;
            return uid is not null && Directory.Exists("/run/user/" + uid) ? "/run/user/" + uid : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int? UnitMainPid()
    {
        try
        {
            var info = new ProcessStartInfo("systemctl") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            AddUserBus(info.Environment, OwnRuntimeFolder());
            foreach (var arg in new[] { "--user", "show", Unit, "--property=MainPID", "--value" })
            {
                info.ArgumentList.Add(arg);
            }

            using var process = Autopilot.Core.Process.ProcessStarter.Start(info)!;
            _ = process.StandardError.ReadToEndAsync(); // no bus or no unit: the empty answer says it
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            // 0: there is no such unit, or it does not run.
            return int.TryParse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Runs one command and returns its exit code; -1 when it cannot start.</summary>
    public static async Task<int> RunAsync(string[] command)
    {
        try
        {
            var info = new ProcessStartInfo(command[0]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            AddUserBus(info.Environment, OwnRuntimeFolder());
            foreach (var arg in command.Skip(1))
            {
                info.ArgumentList.Add(arg);
            }

            using var process = Autopilot.Core.Process.ProcessStarter.Start(info)!;
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return -1;
        }
    }
}
