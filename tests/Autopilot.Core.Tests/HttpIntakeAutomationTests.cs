using System.Net;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0261, slice 1: ready tasks of an HTTP task source are claimed, then imported. The source is a fake handler.</summary>
public sealed class HttpIntakeAutomationTests : IDisposable
{
    private const string Token = "s3cret-token-value-4711";
    private const string EnvName = "TASK_SOURCE_TOKEN";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private LocalTaskService Machine(string name)
    {
        var workspace = new Ws(Path.Combine(_temp, name, "ws"));
        var repo = Path.Combine(_temp, name, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        return new LocalTaskService(workspace, "shop");
    }

    private static HttpIntakeConfig Config(string runner = "desk-1") => new()
    {
        Enabled = true,
        Url = "http://source.test/api/task-source/v1",
        Project = "shop",
        TokenEnvVar = EnvName,
        Runner = runner,
    };

    private static HttpIntakeAutomation Automation(LocalTaskService tasks, FakeSource source, HttpIntakeConfig config, string? token = Token) =>
        new(tasks, new HttpTaskSourceClient(new HttpClient(source), config, name => name == EnvName ? token : null));

    private static SourceTask Ready(string id, int number, params string[] dependsOn) => new()
    {
        Id = id,
        Number = number,
        Title = "Add a cart",
        Body = "The shopper keeps items.",
        Acceptance = [new SourceAcceptance { Number = 2, Text = "Cart survives a restart" }, new SourceAcceptance { Number = 1, Text = "Item can be added" }],
        Labels = ["feature"],
        DependsOn = dependsOn,
        Url = "http://source.test/tasks/" + id,
    };

    private sealed class FakeSource(params SourceTask[] ready) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _claims = [];

        public List<(HttpMethod Method, string Path, string? Auth)> Requests { get; } = [];

        public int ListStatus { get; set; } = 200;

        public void Hold(string id, string runner) => _claims[id] = runner;

        /// <summary>True: every call fails as an unreachable source does.</summary>
        public bool Down { get; set; }

        public HashSet<string> Withdrawn { get; } = [];

        /// <summary>Tasks whose events, comments and release the source answers with 404.</summary>
        public HashSet<string> Refused { get; } = [];

        public List<string> Posted { get; } = [];

        public int Claims(string id) => Requests.Count(r => r.Path.EndsWith($"/tasks/{id}/claim", StringComparison.Ordinal));

        public void TakeAway(string id) => _claims.Remove(id);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (Down)
                {
                    throw new HttpRequestException("The source is not reachable.");
                }

                var path = request.RequestUri!.PathAndQuery;
                Requests.Add((request.Method, path, request.Headers.Authorization?.ToString()));
                if (request.Method == HttpMethod.Get && path.Contains("state=claimed", StringComparison.Ordinal))
                {
                    var held = _claims.Where(c => c.Value == "desk-1").Select(c => new { id = c.Key, number = 1, title = "t", withdrawn = Withdrawn.Contains(c.Key) });
                    return Task.FromResult(Json(HttpStatusCode.OK, held));
                }

                if (request.Method == HttpMethod.Post && (path.EndsWith("/events", StringComparison.Ordinal) || path.EndsWith("/comments", StringComparison.Ordinal) || path.EndsWith("/release", StringComparison.Ordinal)))
                {
                    var id = path[(path.IndexOf("/tasks/", StringComparison.Ordinal) + 7)..path.LastIndexOf('/')];
                    if (Refused.Contains(id))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    }

                    if (!_claims.TryGetValue(id, out var owner) || owner != "desk-1")
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
                    }

                    Posted.Add(path[(path.LastIndexOf('/') + 1)..] + " " + id + " " + request.Content!.ReadAsStringAsync(cancellationToken).Result);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                if (request.Method == HttpMethod.Get && path.StartsWith("/api/task-source/v1/projects/shop/tasks?state=ready&runner=", StringComparison.Ordinal))
                {
                    return Task.FromResult(ListStatus == 200 ? Json(HttpStatusCode.OK, ready) : new HttpResponseMessage((HttpStatusCode)ListStatus));
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/claim", StringComparison.Ordinal))
                {
                    var id = path[(path.IndexOf("/tasks/", StringComparison.Ordinal) + 7)..^"/claim".Length];
                    var runner = JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).Result).RootElement.GetProperty("runner").GetString()!;
                    if (_claims.TryGetValue(id, out var holder) && holder != runner)
                    {
                        return Task.FromResult(Json(HttpStatusCode.Conflict, new { claimedBy = holder }));
                    }

                    _claims[id] = runner;
                    return Task.FromResult(Json(HttpStatusCode.OK, new { leaseUntil = "2026-12-23T12:00:00Z" }));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode code, object body) =>
            new(code) { Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task A_ready_task_is_imported_after_its_claim_with_number_text_acceptance_and_link()
    {
        var tasks = Machine("a");
        var source = new FakeSource(Ready("t-77", 42));

        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.True(report.Succeeded);
        var task = tasks.FindByExternalId("tasksource:t-77")!;
        Assert.Equal(42, task.Number);
        Assert.Equal("Add a cart", task.Title);
        Assert.Equal("http://source.test/tasks/t-77", task.ExternalUrl);
        Assert.StartsWith("The shopper keeps items.", task.Body);
        Assert.Equal(["Item can be added", "Cart survives a restart"], task.AcceptanceTests);
        Assert.Contains("feature", task.Labels);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post], source.Requests.Select(r => r.Method));
        Assert.All(source.Requests, r => Assert.Equal("Bearer " + Token, r.Auth));

        // A second run claims and imports nothing again.
        var again = await Automation(tasks, source, Config()).RunAsync(Config(), default);
        Assert.Equal(1, again.AlreadyImported);
        Assert.Single(source.Requests, r => r.Path.EndsWith("/claim", StringComparison.Ordinal));

        // It is due again only after one interval, and only while enabled.
        var enabled = Config();
        var start = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        Assert.True(HttpIntakeAutomation.IsDue(enabled, null, start));
        Assert.False(HttpIntakeAutomation.IsDue(enabled, start, start.AddSeconds(enabled.IntervalSeconds - 1)));
        Assert.True(HttpIntakeAutomation.IsDue(enabled, start, start.AddSeconds(enabled.IntervalSeconds)));
        Assert.False(HttpIntakeAutomation.IsDue(new HttpIntakeConfig(), null, start));
        Assert.Same(enabled, HttpIntakeAutomation.ConfigOf(new IntakeConfig { Http = enabled }));
    }

    [Fact]
    public async Task A_claim_that_returns_409_imports_nothing_and_is_not_an_error()
    {
        var tasks = Machine("a");
        var source = new FakeSource(Ready("t-1", 1));
        source.Hold("t-1", "desk-2");

        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.True(report.Succeeded);
        Assert.Empty(report.Problems);
        Assert.Equal(1, report.ClaimedByOthers);
        Assert.Empty(tasks.List());
        Assert.DoesNotContain("Could not", tasks.LastIntake()!.Value.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_two_runners_and_one_ready_task_exactly_one_imports_it()
    {
        var a = Machine("a");
        var b = Machine("b");
        var source = new FakeSource(Ready("t-1", 5));

        await Task.WhenAll(
            Automation(a, source, Config("desk-1")).RunAsync(Config("desk-1"), default),
            Automation(b, source, Config("desk-2")).RunAsync(Config("desk-2"), default));

        Assert.Equal(1, new[] { a, b }.Count(t => t.FindByExternalId("tasksource:t-1") is not null));
    }

    [Fact]
    public async Task A_task_with_dependencies_that_are_not_done_is_not_claimed_until_they_are()
    {
        var tasks = Machine("a");
        // t-1 is itself still ready, so t-2 waits for it; t-3 depends on an open local copy.
        tasks.Import(new TaskImport("tasksource:t-0", "Earlier", "", [], false, null, 9));
        var source = new FakeSource(Ready("t-1", 1), Ready("t-2", 2, "t-1"), Ready("t-3", 3, "t-0"));

        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.Equal(2, report.WaitingOnDependencies);
        Assert.Equal([1], report.Imported);
        Assert.Null(tasks.FindByExternalId("tasksource:t-2"));
        Assert.Null(tasks.FindByExternalId("tasksource:t-3"));
        Assert.Single(source.Requests, r => r.Path.EndsWith("/claim", StringComparison.Ordinal));

        tasks.Close(9);
        var later = await Automation(tasks, source, Config()).RunAsync(Config(), default);
        Assert.Equal([3], later.Imported.Order());
    }

    [Fact]
    public async Task A_number_already_used_is_not_claimed_and_a_disabled_intake_makes_no_call()
    {
        var tasks = Machine("a");
        tasks.Add("Local");
        var source = new FakeSource(Ready("t-1", 1));

        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);
        Assert.Single(report.Problems);
        Assert.DoesNotContain(source.Requests, r => r.Path.EndsWith("/claim", StringComparison.Ordinal));

        var off = new FakeSource(Ready("t-9", 9));
        await Automation(tasks, off, Config()).RunAsync(Config() with { Enabled = false }, default);
        Assert.Empty(off.Requests);
    }

    private static async Task<(HttpEventRelay Relay, TaskEventLog Log, FakeSource Source)> ImportedAsync(LocalTaskService tasks)
    {
        var source = new FakeSource(Ready("t-1", 5));
        await Automation(tasks, source, Config()).RunAsync(Config(), default);
        var client = new HttpTaskSourceClient(new HttpClient(source), Config(), name => name == EnvName ? Token : null);
        var log = TaskEventLog.For(tasks.Workspace, "shop");
        return (new HttpEventRelay(log, new SyncOutbox(Path.Combine(tasks.Workspace.ProjectFolder("shop"), "source-outbox")), client), log, source);
    }

    [Fact]
    public async Task Each_event_goes_to_the_source_once_waits_while_it_is_down_and_a_failure_and_a_release_add_their_calls()
    {
        var tasks = Machine("a");
        var (relay, log, source) = await ImportedAsync(tasks);
        log.Record(TaskEventNames.Started, 5, "run-1", e => e with { Branch = "autopilot/5" });
        log.Record(TaskEventNames.Failed, 5, "run-1", e => e with { Reason = "The gate rejected the change." });
        log.Record(TaskEventNames.Labelled, 5, "x", e => e with { Label = "feature" });

        source.Down = true;
        Assert.Equal(0, await relay.RunAsync(default)); // the pool goes on: nothing throws, nothing is lost
        Assert.Empty(source.Posted);

        source.Down = false;
        Assert.Equal(3, await relay.RunAsync(default)); // started, failed and the gate report as a comment
        Assert.Equal(0, await relay.RunAsync(default));
        Assert.Equal(0, await relay.RunAsync(default));
        Assert.Equal(2, source.Posted.Count(p => p.StartsWith("events t-1 ", StringComparison.Ordinal)));
        Assert.Equal(1, source.Posted.Count(p => p.StartsWith("comments t-1 ", StringComparison.Ordinal)));
        var started = JsonDocument.Parse(source.Posted.First(p => p.Contains("\"started\"", StringComparison.Ordinal))["events t-1 ".Length..]).RootElement;
        Assert.Equal("desk-1", started.GetProperty("runner").GetString());
        Assert.Equal("autopilot/5", started.GetProperty("branch").GetString());
        Assert.False(string.IsNullOrEmpty(started.GetProperty("idempotencyKey").GetString()));
        Assert.Contains(source.Posted, p => p.StartsWith("comments", StringComparison.Ordinal) && p.Contains("The gate rejected the change.", StringComparison.Ordinal));

        log.Record(TaskEventNames.Released, 5, "run-1");
        Assert.Equal(2, await relay.RunAsync(default));
        Assert.StartsWith("release t-1", source.Posted.Last(), StringComparison.Ordinal);

        // A claim this runner no longer holds is final: the event is dropped, not retried for ever.
        log.Record(TaskEventNames.Merged, 5, "run-1");
        source.TakeAway("t-1");
        Assert.Equal(1, await relay.RunAsync(default));
        Assert.Equal(0, await relay.RunAsync(default));
    }

    [Fact]
    public async Task A_task_the_source_refuses_with_404_does_not_hold_back_the_events_of_other_tasks()
    {
        var tasks = Machine("a");
        var source = new FakeSource(Ready("t-1", 5), Ready("t-2", 6));
        await Automation(tasks, source, Config()).RunAsync(Config(), default);
        var client = new HttpTaskSourceClient(new HttpClient(source), Config(), name => name == EnvName ? Token : null);
        var log = TaskEventLog.For(tasks.Workspace, "shop");
        var relay = new HttpEventRelay(log, new SyncOutbox(Path.Combine(tasks.Workspace.ProjectFolder("shop"), "source-outbox")), client);

        source.Refused.Add("t-1");
        log.Record(TaskEventNames.Started, 5, "run-1");
        log.Record(TaskEventNames.Started, 6, "run-2");

        Assert.Equal(1, await relay.RunAsync(default));
        Assert.Single(source.Posted, p => p.StartsWith("events t-2 ", StringComparison.Ordinal));

        // The refused item is tried a capped number of times, then given up: it is not retried for ever.
        for (var i = 0; i < HttpEventRelay.MaxRefusals + 2; i++)
        {
            await relay.RunAsync(default);
        }

        var refusedCalls = source.Requests.Count(r => r.Path.EndsWith("/tasks/t-1/events", StringComparison.Ordinal));
        Assert.Equal(HttpEventRelay.MaxRefusals, refusedCalls);
        Assert.Single(source.Posted, p => p.StartsWith("events t-2 ", StringComparison.Ordinal));
    }

    [Fact]
    public void Agent_ready_auto_queue_queues_nothing_when_the_project_guard_is_off_and_says_why()
    {
        var http = Config() with { AutoQueue = IntakeAutoQueue.AgentReady };
        var queued = new List<string>();
        string? Queue(string id) { queued.Add(id); return id == "6" ? "is parked." : null; }

        var off = HttpIntakeAutomation.QueueImported(http, new AutoQueueConfig { Enabled = false }, [5, 6], Queue);
        Assert.Empty(queued);
        Assert.Contains("autoQueue.enabled is false", off, StringComparison.Ordinal);

        var on = HttpIntakeAutomation.QueueImported(http, new AutoQueueConfig { Enabled = true }, [5, 6], Queue);
        Assert.Equal(["5", "6"], queued);
        Assert.Equal("#6 is parked.", on);
    }

    [Fact]
    public async Task The_keeper_renews_leases_closes_withdrawn_and_lost_tasks_and_ignores_an_unreachable_source()
    {
        var tasks = Machine("a");
        var (relay, _, source) = await ImportedAsync(tasks);
        var client = new HttpTaskSourceClient(new HttpClient(source), Config(), name => name == EnvName ? Token : null);
        var keeper = new HttpClaimKeeper(tasks, client, relay);

        Assert.Empty(await keeper.CheckAsync(default));
        Assert.Equal(2, source.Claims("t-1")); // the claim at import and one renewal
        Assert.False(tasks.Get(5)!.Closed);

        source.Down = true;
        Assert.Empty(await keeper.CheckAsync(default));
        Assert.False(tasks.Get(5)!.Closed);

        source.Down = false;
        source.Withdrawn.Add("t-1");
        Assert.Equal(["5"], await keeper.CheckAsync(default));
        Assert.True(tasks.Get(5)!.Closed);
        Assert.Equal(2, source.Claims("t-1")); // no renewal for a withdrawn task

        var other = Machine("b");
        var (_, _, lostSource) = await ImportedAsync(other);
        lostSource.TakeAway("t-1");
        var lostKeeper = new HttpClaimKeeper(other, new HttpTaskSourceClient(new HttpClient(lostSource), Config(), name => name == EnvName ? Token : null));
        Assert.Equal(["5"], await lostKeeper.CheckAsync(default));
        Assert.Contains(other.Show(5)!.History, h => (h.Summary + h.Detail).Contains("branch is left in place", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_running_pool_renews_the_lease_and_stops_a_withdrawn_task_and_a_stopped_pool_renews_nothing()
    {
        var tasks = Machine("a");
        var (relay, _, source) = await ImportedAsync(tasks);
        var keeper = new HttpClaimKeeper(tasks, new HttpTaskSourceClient(new HttpClient(source), Config(), name => name == EnvName ? Token : null), relay);
        var pool = new PoolService(tasks.Workspace, "shop");
        pool.Add("5");
        var started = new TaskCompletionSource();
        var cancelled = false;
        var checks = 0;
        var run = new PoolRunner(pool, new RunStore(tasks.Workspace, "shop"), new ProjectRunLock(tasks.Workspace, _ => false, () => 1, TimeProvider.System), "shop",
            async (id, token) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                SourceClaimInterval = TimeSpan.Zero,
                SourceClaimCheck = async token =>
                {
                    Interlocked.Increment(ref checks);
                    var lost = await keeper.CheckAsync(token);
                    if (source.Claims("t-1") >= 3)
                    {
                        source.Withdrawn.Add("t-1"); // a person takes the task back after the lease was renewed
                    }

                    return lost;
                },
                State = new PoolStateStore(tasks.Workspace, "shop"),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(cancelled);
        Assert.True(tasks.Get(5)!.Closed);
        Assert.True(source.Claims("t-1") >= 3);
        var after = (checks, source.Claims("t-1"));
        await Task.Delay(200); // pause-allowed: proves that nothing happens after the run, so no event exists to wait for
        Assert.Equal(after, (checks, source.Claims("t-1")));
    }

    [Fact]
    public async Task The_token_is_in_no_setting_report_note_or_error()
    {
        var tasks = Machine("a");
        var config = Config();
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(config), StringComparison.Ordinal);
        Assert.Contains(EnvName, JsonSerializer.Serialize(config), StringComparison.Ordinal);

        var failing = new FakeSource(Ready("t-1", 1)) { ListStatus = 500 };
        var failed = await Automation(tasks, failing, config).RunAsync(config, default);
        Assert.False(failed.Succeeded);
        Assert.DoesNotContain(Token, failed.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, tasks.LastIntake()!.Value.Note, StringComparison.Ordinal);

        var noToken = new FakeSource(Ready("t-1", 1));
        var missing = await Automation(tasks, noToken, config, token: null).RunAsync(config, default);
        Assert.False(missing.Succeeded);
        Assert.Contains(EnvName, missing.Error, StringComparison.Ordinal);
        Assert.Empty(noToken.Requests);

        var ok = await Automation(tasks, new FakeSource(Ready("t-1", 1)), config).RunAsync(config, default);
        Assert.DoesNotContain(Token, ok.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, tasks.Show(1)!.Task.Body + string.Join(' ', tasks.Show(1)!.History.Select(h => h.Summary + h.Detail)), StringComparison.Ordinal);
    }
}
