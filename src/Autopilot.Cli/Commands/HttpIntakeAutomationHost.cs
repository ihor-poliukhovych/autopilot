using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the built-in HTTP intake (ADR 0261) while a pool runs: on each turn of the pool loop it imports the ready tasks of the
/// task source when one interval (<c>intake.http.intervalSeconds</c>) has passed, queues them as <c>intake.http.autoQueue</c>
/// says, and keeps the leases of the tasks this machine holds. With <c>intake.http.enabled</c> false no call is made. A stopped
/// pool renews no lease and imports nothing.
/// </summary>
internal static class HttpIntakeAutomationHost
{
    /// <summary>The loop turn: imports when due, then renews the leases. Returns the tasks whose claim was lost or withdrawn.</summary>
    public static Func<CancellationToken, Task<IReadOnlyList<string>>>? CreateTick(ProjectTarget target, Autopilot.Core.Workspace.Workspace workspace, string projectKey, TimeProvider clock)
    {
        if (target.LocalTasks is not { } local)
        {
            return null;
        }

        var settings = new ProjectSettingsService(target.RepoRoot, target.DataFolder);
        var state = new PoolStateStore(workspace, projectKey);
        var pool = new PoolService(workspace, projectKey);
        DateTimeOffset? lastCheck = null;
        return async ct =>
        {
            HttpIntakeConfig http;
            try
            {
                http = HttpIntakeAutomation.ConfigOf(settings.Read().Config.Intake);
            }
            catch (ConfigException)
            {
                return [];
            }

            if (!http.Enabled || !IsComplete(http))
            {
                return [];
            }

            var client = HttpTaskSourceClient.Create(http);
            var now = clock.GetUtcNow();
            if (HttpIntakeAutomation.IsDue(http, lastCheck, now))
            {
                lastCheck = now;
                var report = await new HttpIntakeAutomation(local, client, clock).RunAsync(http, ct).ConfigureAwait(false);
                if (string.Equals(http.EffectiveAutoQueue, IntakeAutoQueue.AgentReady, StringComparison.Ordinal))
                {
                    foreach (var number in report.Imported)
                    {
                        GithubIntakeAutomationHost.QueueAsAgentReady(state, pool, clock, number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
            }

            return await new HttpClaimKeeper(local, client).CheckAsync(ct).ConfigureAwait(false);
        };
    }

    /// <summary>How often the loop turn runs: a third of the lease, so a lease is renewed several times, and not slower than the interval.</summary>
    public static TimeSpan TickInterval(HttpIntakeConfig http) =>
        TimeSpan.FromSeconds(Math.Clamp(Math.Min(http.LeaseSeconds / 3, http.IntervalSeconds), 5, 300));

    private static bool IsComplete(HttpIntakeConfig http) =>
        !string.IsNullOrWhiteSpace(http.Url) && !string.IsNullOrWhiteSpace(http.Project)
        && !string.IsNullOrWhiteSpace(http.Runner) && !string.IsNullOrWhiteSpace(http.TokenEnvVar);
}
