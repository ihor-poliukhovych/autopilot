using System.Diagnostics;

namespace Autopilot.Core.Jobs;

/// <summary>Starts a program that keeps running after the caller exits, with no window and no shared console.</summary>
public sealed class DetachedProcessLauncher : IJobLauncher
{
    public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(fileName) { WorkingDirectory = workingDirectory, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (OperatingSystem.IsWindows())
        {
            // A shell-executed process is not a child of this console, so closing the terminal does not stop it.
            startInfo.UseShellExecute = true;
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        }
        else
        {
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardInput = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
        }

        using var process = Autopilot.Core.Process.ProcessStarter.Start(startInfo) ?? throw new InvalidOperationException($"{fileName} could not be started.");
        return process.Id;
    }

    public StartedScript LaunchScript(string script, string workingDirectory)
    {
        ProcessStartInfo startInfo;
        if (!OperatingSystem.IsWindows())
        {
            // Nowhere: a pipe to this program breaks when it exits, and a log could keep what the script prints of its environment.
            startInfo = new ProcessStartInfo("/bin/sh") { WorkingDirectory = workingDirectory, CreateNoWindow = true, UseShellExecute = false };
            foreach (var argument in new[] { "-c", "exec \"$0\" </dev/null >/dev/null 2>&1", script })
            {
                startInfo.ArgumentList.Add(argument);
            }
        }
        else
        {
            var wrapper = Path.Combine(Path.GetDirectoryName(script)!, Updates.PoolStartScript.WindowsWrapperName);
            File.WriteAllText(wrapper, WindowsStartScript(script));
            startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /s /c \"\"{wrapper}\"\"")
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
        }

        var process = Autopilot.Core.Process.ProcessStarter.Start(startInfo) ?? throw new InvalidOperationException($"{script} could not be started.");
        return new StartedScript(process.Id, wait =>
        {
            using (process)
            {
                return process.WaitForExit(wait) ? process.ExitCode : null;
            }
        });
    }

    /// <summary>
    /// The batch file that starts a script on Windows: cmd.exe looks in the current folder (the repository) first for a bare
    /// name, unless the variable set here says not to.
    /// </summary>
    public static string WindowsStartScript(string script) =>
        "@echo off\r\nset \"NoDefaultCurrentDirectoryInExePath=1\"\r\n\"" + script.Replace("%", "%%", StringComparison.Ordinal) + "\"\r\n";
}

/// <summary>
/// Kills one process and leaves the processes it started running. For stopping the web UI: the pool runs and jobs
/// started from it are its child processes, and a restart of the UI must not stop their work.
/// </summary>
public sealed class SingleProcessKiller : IProcessKiller
{
    public void Kill(int pid)
    {
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        process.Kill(entireProcessTree: false);
    }
}

/// <summary>Kills one process and the processes it started.</summary>
public sealed class ProcessTreeKiller : IProcessKiller
{
    public void Kill(int pid)
    {
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        process.Kill(entireProcessTree: true);
    }
}
