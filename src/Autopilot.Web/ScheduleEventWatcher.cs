using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// Looks for events that an automation waits for (task 585, slice 7). The UI process runs it every minute: when an event is
/// due for an automation that is on, it starts <c>schedule tick</c> as a background process, which runs the agent. The once-only
/// key makes a second start harmless: an event fires an automation once.
/// </summary>
public sealed class ScheduleEventWatcher(WebUiOptions options, Func<string, IScheduleEventSource>? sourceOf = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Checks every project once. Returns the keys of the projects where a tick was started.</summary>
    public IReadOnlyList<string> Check()
    {
        var started = new List<string>();
        foreach (var project in new ProjectRegistry(options.Workspace).List())
        {
            var store = new PromptScheduleStore(options.Workspace, project.Key);
            IScheduleEventSource source = sourceOf is null ? new WorkspaceScheduleEventSource(options.Workspace, project.Key) : sourceOf(project.Key);
            if (new ScheduleTicker(store, null, source, options.Clock).Due().Count == 0)
            {
                continue;
            }

            List<string> args = [.. options.Program.Arguments, "schedule", "tick", "--project", project.Key, "--workspace", options.Workspace.Root];
            options.Launcher.Launch(options.Program.File, args, project.RepositoryFolder);
            started.Add(project.Key);
        }

        return started;
    }

    /// <summary>Checks every <see cref="Interval"/> until cancelled. A failed check is tried again at the next one.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    Check();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    options.RequestLog?.Invoke($"schedule events: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped with the UI.
        }
    }
}
