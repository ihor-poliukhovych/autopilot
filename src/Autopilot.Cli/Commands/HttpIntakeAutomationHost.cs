using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the built-in HTTP intake (ADR 0261). While a pool runs, beside the pool loop: it imports the ready tasks when one
/// interval (<c>intake.http.intervalSeconds</c>) has passed, queues them as <c>intake.http.autoQueue</c> says, and keeps the
/// leases of the tasks this machine holds. While none runs, the <c>task-source-intake</c> schedule imports, keeps the claims
/// and reads the comments of the tasks that wait for a person, and delivers what is pending. With <c>intake.http.enabled</c>
/// false no call is made.
/// </summary>
internal static class HttpIntakeAutomationHost
{
    /// <summary>The time one tick may spend on the source, all calls together.</summary>
    public static readonly TimeSpan TickTimeout = TimeSpan.FromMinutes(1);

    /// <summary>Why the last import queued nothing or not every task (the intake note), or null.</summary>
    internal static string? LastNote { get; private set; }

    /// <summary>One run of the schedule: imports once when no pool run does it, and starts a pool run for what it queued.</summary>
    public static async Task<BuiltInResult> RunAsync(CliContext context, ProjectTarget target, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var clock = TimeProvider.System;
        var config = new ProjectSettingsService(target.RepoRoot, target.DataFolder).Read().Config;
        var http = HttpIntakeAutomation.ConfigOf(config.Intake);
        if (!IsComplete(http))
        {
            return new BuiltInResult(true, $"{GithubIntakeAutomationReport.NothingNew} the HTTP task source intake is off or incomplete for this project.");
        }

        if (target.LocalTasks is not { } local)
        {
            return new BuiltInResult(false, "This project keeps its tasks in a tracker, so the HTTP task source does not apply.");
        }

        var state = new PoolStateStore(workspace, project.Key);
        if (state.IsRunAlive(clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, context.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId))
        {
            return new BuiltInResult(true, $"{GithubIntakeAutomationReport.NothingNew} a pool run is alive and takes in the tasks of the source itself.");
        }

        var pool = new PoolService(workspace, project.Key);
        var before = IntakePoolAutoStart.Snapshot(pool);
        var client = ClientFor(context, http);
        var relay = new RelayHolder(workspace, project.Key, () => http, clock, target.RepoRoot, target.DataFolder, config => ClientFor(context, config), context.Out.WriteLine).Current();
        var hooks = Hooks(target, workspace, project.Key, state, pool, context, http, onlyWaiting: true);
        var keeper = new HttpClaimKeeper(local, client, relay, hooks, clock);
        var gone = new List<string>();
        HttpIntakeReport report;
        try
        {
            // The claims first: a slow import or delivery must not let a lease run out.
            gone.AddRange(await Limited(token => keeper.RenewAsync(token, ct), ct).ConfigureAwait(false));
            report = await Limited(token => new HttpIntakeAutomation(local, client, clock).RunAsync(http, token), ct).ConfigureAwait(false);
            gone.AddRange(await Limited(token => keeper.FollowUpAsync(token, ct), ct).ConfigureAwait(false));
        }
        catch (SourceClaimsUnreadableException ex)
        {
            return new BuiltInResult(false, ex.Message);
        }

        var queueNote = HttpIntakeAutomation.QueueImported(http, config.AutoQueue, report.Imported, id => GithubIntakeAutomationHost.QueueAsAgentReady(state, pool, clock, id));
        var goneNote = gone.Count == 0 ? null : $"The claim is gone for {string.Join(", ", gone.Select(id => "#" + id))}; closed here.";
        var text = string.Join(' ', new[] { report.Summary, queueNote, HttpIntakeAutomation.LeaseNote(http, report), goneNote, relay?.Problem }.Where(t => t is not null))
            + IntakePoolAutoStart.AfterIntake(context, target, state, pool, before, clock);
        var nothing = report.Succeeded && gone.Count == 0 && report.Imported.Count == 0 && (report.Reopened?.Count ?? 0) == 0 && report.Problems.Count == 0;
        return new BuiltInResult(report.Succeeded, nothing ? $"{GithubIntakeAutomationReport.NothingNew} {text}" : text);
    }

    // Each part of a run gets its own time, so one cannot use up another's.
    private static async Task<T> Limited<T>(Func<CancellationToken, Task<T>> part, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TickTimeout);
        return await part(limit.Token).ConfigureAwait(false);
    }

    private static HttpTaskSourceClient ClientFor(CliContext? context, HttpIntakeConfig http) =>
        (context?.TaskSourceClient ?? HttpTaskSourceClient.Create)(http);

    /// <summary>The loop turn: renews the leases, imports when due, then takes edits and answers and delivers. Returns the tasks whose claim was lost or withdrawn.</summary>
    public static Func<CancellationToken, Task<IReadOnlyList<string>>>? CreateTick(ProjectTarget target, Autopilot.Core.Workspace.Workspace workspace, string projectKey, TimeProvider clock, RelayHolder? relays = null, CliContext? context = null, TimeSpan? timeout = null)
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

            if (!IsComplete(http))
            {
                return [];
            }

            var client = ClientFor(context, http);
            var keeper = new HttpClaimKeeper(local, client, relays?.Current(), Hooks(target, workspace, projectKey, state, pool, context, http), clock);
            try
            {
                // The claims first, each part with its own time, so a slow import or delivery never holds up a renewal.
                var lost = new List<string>(await Limited(token => keeper.RenewAsync(token, ct), ct, timeout).ConfigureAwait(false));
                var now = clock.GetUtcNow();
                if (HttpIntakeAutomation.IsDue(http, lastCheck, now))
                {
                    lastCheck = now;
                    try
                    {
                        var report = await Limited(token => new HttpIntakeAutomation(local, client, clock).RunAsync(http, token), ct, timeout).ConfigureAwait(false);
                        LastNote = HttpIntakeAutomation.QueueImported(http, guard, report.Imported, id => GithubIntakeAutomationHost.QueueAsAgentReady(state, pool, clock, id));
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Out of time: the next interval tries again.
                    }
                }

                lost.AddRange(await Limited(token => keeper.FollowUpAsync(token, ct), ct, timeout).ConfigureAwait(false));
                return lost;
            }
            catch (SourceClaimsUnreadableException ex)
            {
                LastNote = ex.Message;
                return [];
            }
        };
    }

    /// <summary>
    /// What the keeper needs from the pool: an edit waits while a step of the task runs, a person's comment is an answer only for a
    /// task whose stored triage is needs-human, and an answer triages the task again and puts it back in the pool, as <c>task answer</c> does.
    /// </summary>
    internal static HttpClaimHooks Hooks(ProjectTarget target, Autopilot.Core.Workspace.Workspace workspace, string projectKey, PoolStateStore state, PoolService pool, CliContext? context,
        HttpIntakeConfig http, bool onlyWaiting = false) => new()
    {
        RenewEvery = TickInterval(http),
        Keeps = onlyWaiting
            ? async (task, ct) => state.Parked().Any(p => p.WorkItemId == task.Id)
                || (await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(task.Id, ct).ConfigureAwait(false))?.Label == TriageLabel.NeedsHuman
            : null,
        IsRunning = task => state.Slots().Any(s => s.State == "running" && s.WorkItemId == task.Id),
        AwaitsAnswer = async (task, ct) => (await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(task.Id, ct).ConfigureAwait(false))?.Label == TriageLabel.NeedsHuman,
        LinkQuestion = async (task, ct) =>
            await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(task.Id, ct).ConfigureAwait(false) is { Label: TriageLabel.NeedsHuman } stored
                && Autopilot.Core.Net.LinkTrust.HostOf(stored.Topic, stored.Reason) is not null ? stored : null,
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
    };

    /// <summary>
    /// The one event relay of a pool run (ADR 0261). It is also the run's sync publisher: each lifecycle event the pool records goes
    /// to <c>POST /tasks/{id}/events</c> through the file outbox. The settings are read again at each call; with the intake off or
    /// incomplete nothing is sent. One instance serves the pool and the lease tick, so an event is never sent twice at once.
    /// </summary>
    internal sealed class RelayHolder(Autopilot.Core.Workspace.Workspace workspace, string projectKey, Func<HttpIntakeConfig> config, TimeProvider clock, string repoRoot, string? dataFolder,
        Func<HttpIntakeConfig, HttpTaskSourceClient>? clients = null, Action<string>? say = null) : Autopilot.Core.Sync.ITaskSyncPublisher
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
                    _relay = new HttpEventRelay(Autopilot.Core.Sync.TaskEventLog.For(workspace, projectKey), outbox, (clients ?? HttpTaskSourceClient.Create)(http), clock,
                        number => Autopilot.Core.Sync.TaskProgress.Read(workspace, projectKey, repoRoot, dataFolder, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        number => Autopilot.Core.Tasks.AtResultReader.ReadPublished(repoRoot, number.ToString(System.Globalization.CultureInfo.InvariantCulture), dataFolder),
                        SourceClaimStore.For(workspace, projectKey), new LocalTaskService(workspace, projectKey))
                    { Say = say };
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

    internal static bool IsComplete(HttpIntakeConfig http) => http.IsComplete;
}
