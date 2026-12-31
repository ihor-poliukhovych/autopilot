using System.Diagnostics;

namespace Autopilot.Core.Process;

/// <summary>
/// The one place that starts a prepared <see cref="ProcessStartInfo"/>. It adds no timeout, redirection, encoding or
/// environment of its own: the caller sets those on the start info. A program given by name is started by its full path
/// (<see cref="ProgramPath"/>). A change to how programs are started is made here.
/// </summary>
public static class ProcessStarter
{
    /// <summary>Starts the process the start info describes; null when no new process was started (see <see cref="System.Diagnostics.Process.Start(ProcessStartInfo)"/>).</summary>
    public static System.Diagnostics.Process? Start(ProcessStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        ProgramPath.Apply(info);
        return System.Diagnostics.Process.Start(info);
    }
}
