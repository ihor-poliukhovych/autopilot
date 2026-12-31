using System.Diagnostics;

namespace Autopilot.Core.Process;

/// <summary>
/// Asks a tool of the computer for its version (<c>python --version</c>, <c>go version</c>). The tool is the one the PATH names,
/// started without a shell (ADR 0338), and the same one a build command in the shell gets; it runs in the project's folder because a version manager picks the version by it.
/// </summary>
public static class ToolVersion
{
    /// <param name="command">The program and its plain arguments, separated by spaces.</param>
    public static Task<ProcessResult> RunAsync(string command, string folder, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var start = new ProcessStartInfo(ProgramPath.Find(parts[0], asShell: true) ?? parts[0]) { WorkingDirectory = folder };
        foreach (var argument in parts.Skip(1))
        {
            start.ArgumentList.Add(argument);
        }

        // The PATH may name a batch file: cmd.exe then looks up the names in it without the current folder.
        var variables = new Dictionary<string, string?> { ["NoDefaultCurrentDirectoryInExePath"] = "1" };

        // Environment, profile folder and containment are those of the project's own commands (ShellRunner).
        return ProcessRunner.RunAsync(start, timeout, variables, ct, cleanEnvironment: true, isolateProfile: true, containCommand: true);
    }
}
