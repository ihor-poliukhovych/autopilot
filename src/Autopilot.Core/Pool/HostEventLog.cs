using System.Diagnostics;
using System.Globalization;

namespace Autopilot.Core.Pool;

/// <summary>Task 1199: finds how a process ended in the host's event log, when the machine itself stayed up.</summary>
public interface IHostEventLog
{
    /// <summary>A short text for the crash or resource event that names <paramref name="pid"/> between the two times; null when none.</summary>
    string? Find(int pid, DateTimeOffset from, DateTimeOffset to);
}

/// <summary>Reads the Windows Application log (Application Error, .NET Runtime, Resource-Exhaustion-Detector) with <c>wevtutil</c>.</summary>
public sealed class WindowsHostEventLog : IHostEventLog
{
    private static readonly string[] Providers = ["Application Error", ".NET Runtime", "Resource-Exhaustion-Detector", "Windows Error Reporting"];

    public string? Find(int pid, DateTimeOffset from, DateTimeOffset to)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var query = string.Create(CultureInfo.InvariantCulture,
            $"*[System[TimeCreated[@SystemTime>='{from.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}' and @SystemTime<='{to.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
        var info = new ProcessStartInfo("wevtutil") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "qe", "Application", "/q:" + query, "/f:text", "/c:300" })
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Autopilot.Core.Process.ProcessStarter.Start(info);
        if (process is null)
        {
            return null;
        }

        var text = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(8000))
        {
            process.Kill(entireProcessTree: true);
            return null;
        }

        return Pick(text.GetAwaiter().GetResult(), pid);
    }

    /// <summary>Picks the first event block of a known provider that names the process id (decimal or as 0x hex).</summary>
    internal static string? Pick(string output, int pid)
    {
        var decimalId = pid.ToString(CultureInfo.InvariantCulture);
        var hexId = "0x" + pid.ToString("x", CultureInfo.InvariantCulture);
        foreach (var block in output.Split("Event[", StringSplitOptions.RemoveEmptyEntries))
        {
            var provider = Providers.FirstOrDefault(p => block.Contains("Source: " + p, StringComparison.OrdinalIgnoreCase));
            if (provider is null
                || !(block.Contains("Process ID: " + hexId, StringComparison.OrdinalIgnoreCase)
                    || block.Contains("Process ID: " + decimalId, StringComparison.Ordinal)
                    || block.Contains("(" + decimalId + ")", StringComparison.Ordinal)
                    || block.Contains("process id: " + hexId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var description = block.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.Contains(':', StringComparison.Ordinal) || l.StartsWith("Faulting", StringComparison.Ordinal) || l.Contains("memory", StringComparison.OrdinalIgnoreCase));
            return $"{provider} event for pid {pid}: {description ?? "see the Application event log"}".Trim();
        }

        return null;
    }
}
