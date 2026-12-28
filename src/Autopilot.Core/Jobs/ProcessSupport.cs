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
