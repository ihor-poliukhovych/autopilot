using Autopilot.Core;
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
    /// <summary>Why the last import queued nothing or not every task (the intake note), or null.</summary>
    internal static string? LastNote { get; private set; }

    /// <summary>The loop turn: imports when due, then renews the leases. Returns the tasks whose claim was lost or withdrawn.</summary>
    public static Func<CancellationToken, Task<IReadOnlyList<string>>>? CreateTick(ProjectTarget target, Autopilot.Core.Workspace.Workspace workspace, string projectKey, TimeProvider clock, RelayHolder? relays = null, CliContext? context = null)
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
            AutoQueueConfig guard;
            try
            {
                var config = settings.Read().Config;
                http = HttpIntakeAutomation.ConfigOf(config.Intake);
                guard = config.AutoQueue;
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
                LastNote = HttpIntakeAutomation.QueueImported(http, guard, report.Imported, id => GithubIntakeAutomationHost.QueueAsAgentReady(state, pool, clock, id));
            }

            return await new HttpClaimKeeper(local, client, relays?.Current(), Hooks(target, workspace, projectKey, state, pool, context)).CheckAsync(ct).ConfigureAwait(false);
        };
    }

    /// <summary>
    /// What the keeper needs from the pool: an edit waits while a step of the task runs, a person's comment is an answer only for a
    /// task whose stored triage is needs-human, and an answer triages the task again and puts it back in the pool, as <c>task answer</c> does.
    /// </summary>
    internal static HttpClaimHooks Hooks(ProjectTarget target, Autopilot.Core.Workspace.Workspace workspace, string projectKey, PoolStateStore state, PoolService pool, CliContext? context) => new()
    {
        IsRunning = task => state.Slots().Any(s => s.State == "running" && s.WorkItemId == task.Id),
        AwaitsAnswer = async (task, ct) => (await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(task.Id, ct).ConfigureAwait(false))?.Label == TriageLabel.NeedsHuman,
        Answered = async (task, ct) =>
        {
            state.Unpark(task.Id);
            if (context is not null)
            {
                await PipelineCommands.TriageInProcessAsync(target, task.Id, false, null, context, ct).ConfigureAwait(false);
            }

            if ((await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(task.Id, ct).ConfigureAwait(false))?.Label == TriageLabel.AgentReady)
            {
                pool.Add(task.Id);
            }
        },
        Cursor = new SourceCursorStore(Path.Combine(workspace.ProjectFolder(projectKey), "source-cursor.txt")),
    };

    /// <summary>
    /// The one event relay of a pool run (ADR 0261). It is also the run's sync publisher: each lifecycle event the pool records goes
    /// to <c>POST /tasks/{id}/events</c> through the file outbox. The settings are read again at each call; with the intake off or
    /// incomplete nothing is sent. One instance serves the pool and the lease tick, so an event is never sent twice at once.
    /// </summary>
    internal sealed class RelayHolder(Autopilot.Core.Workspace.Workspace workspace, string projectKey, Func<HttpIntakeConfig> config, TimeProvider clock, string repoRoot, string? dataFolder) : Autopilot.Core.Sync.ITaskSyncPublisher
    {
        private readonly object _lock = new();
        private HttpIntakeConfig? _built;
        private HttpEventRelay? _relay;

        public HttpEventRelay? Current()
        {
            var http = config();
            if (!IsComplete(http))
            {
                return null;
            }

            lock (_lock)
            {
                if (_relay is null || _built != http)
                {
                    var outbox = new Autopilot.Core.Sync.SyncOutbox(Path.Combine(workspace.ProjectFolder(projectKey), "source-outbox"));
                    _relay = new HttpEventRelay(Autopilot.Core.Sync.TaskEventLog.For(workspace, projectKey), outbox, HttpTaskSourceClient.Create(http), clock,
                        number => Autopilot.Core.Sync.TaskProgress.Read(workspace, projectKey, repoRoot, dataFolder, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        number => Autopilot.Core.Tasks.AtResultReader.Read(repoRoot, number.ToString(System.Globalization.CultureInfo.InvariantCulture), dataFolder));
                    _built = http;
                }

                return _relay;
            }
        }

        public async Task PublishAsync(Autopilot.Core.Sync.TaskSyncEvent syncEvent, CancellationToken ct)
        {
            if (Current() is { } relay)
            {
                await relay.PublishAsync(syncEvent, ct).ConfigureAwait(false);
            }
        }

        public async Task FlushPendingAsync(CancellationToken ct)
        {
            if (Current() is { } relay)
            {
                await relay.FlushPendingAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>How often the loop turn runs: a third of the lease, so a lease is renewed several times, and not slower than the interval.</summary>
    public static TimeSpan TickInterval(HttpIntakeConfig http) =>
        TimeSpan.FromSeconds(Math.Clamp(Math.Min(http.LeaseSeconds / 3, http.IntervalSeconds), 5, 300));

    internal static bool IsComplete(HttpIntakeConfig http) =>
        http.Enabled && !string.IsNullOrWhiteSpace(http.Url) && !string.IsNullOrWhiteSpace(http.Project)
        && !string.IsNullOrWhiteSpace(http.Runner) && !string.IsNullOrWhiteSpace(http.TokenEnvVar);
}
