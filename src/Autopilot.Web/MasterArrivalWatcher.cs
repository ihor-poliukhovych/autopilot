using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Autopilot mode: every minute, starts the master's review of the questions that arrived in an Inbox (ADR 0207).</summary>
public sealed class MasterArrivalWatcher(WebUiOptions options, ProjectScopes scopes, TaskOperations tasks)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await CheckAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The UI stops.
        }
    }

    /// <summary>Looks at every project once. Returns the keys of the projects where a review was started.</summary>
    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct)
    {
        var started = new List<string>();
        foreach (var project in new ProjectRegistry(options.Workspace).List().Where(p => p.TaskSource == ProjectRegistry.LocalSource))
        {
            try
            {
                if (await tasks.ReviewArrivalsAsync(scopes.Get(project.Key), ct).ConfigureAwait(false))
                {
                    started.Add(project.Key);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A project that cannot be read now is looked at again in a minute.
                options.RequestLog?.Invoke($"master review of {project.Key}: {ex.Message}");
            }
        }

        return started;
    }
}
