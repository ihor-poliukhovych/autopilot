using System.Net;
using System.Text;
using Autopilot.Core.Intake;
using Autopilot.Core.Pool;
using Autopilot.Core.Spec;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0261: what a person did here stays done, a doubtful lease is none, and one bad thing does not stop the rest.</summary>
public sealed partial class HttpIntakeAutomationTests
{
    private static HttpEventRelay RelayFor(LocalTaskService tasks, TaskEventLog log, FakeSource source) =>
        new(log, new SyncOutbox(Path.Combine(tasks.Workspace.ProjectFolder("shop"), "source-outbox")), Client(source),
            claims: SourceClaimStore.For(tasks.Workspace, "shop"), tasks: tasks);

    private static string ClaimFile(LocalTaskService tasks) => Path.Combine(tasks.Workspace.ProjectFolder("shop"), "source-claims.json");

    [Fact]
    public async Task A_task_a_person_closed_gives_its_claim_back_once_and_is_never_taken_here_again()
    {
        var tasks = Machine("a");
        var (_, log, source) = await ImportedAsync(tasks);
        var relay = RelayFor(tasks, log, source);
        log.Record(TaskEventNames.Started, 5, "run-1");
        source.Down = true;
        await relay.RunAsync(default);
        tasks.Close(5, "ann");
        source.Down = false;

        await new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default);
        await new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default);

        Assert.Equal(["events", "release"], source.Posted.Select(p => p.Split(' ')[0])); // the waiting event first
        var again = await Automation(tasks, source, Config()).RunAsync(Config(), default);
        Assert.Equal(1, again.AlreadyImported);
        Assert.True(tasks.Get(5)!.Closed);

        // An event that comes late does not take the released task back.
        source.TakeAway("t-1");
        var claims = source.Claims("t-1");
        log.Record(TaskEventNames.Merged, 5, "run-1");
        await relay.RunAsync(default);
        Assert.Equal(claims, source.Claims("t-1"));
    }

    [Fact]
    public async Task A_close_by_a_person_after_a_lost_claim_keeps_the_task_closed()
    {
        var tasks = Machine("a");
        var (relay, _, source) = await ImportedAsync(tasks);
        source.Hold("t-1", "desk-2");
        await new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default);
        tasks.Close(5, "ann", TaskEventNames.CloseReasons.ByPerson); // already closed; the person says it stays so

        source.Expire("t-1");
        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.Empty(report.Reopened!);
        Assert.True(tasks.Get(5)!.Closed);
    }

    [Fact]
    public async Task A_task_won_back_leaves_the_parked_list_and_keeps_what_was_added_to_its_text()
    {
        var tasks = Machine("a");
        var (relay, _, source) = await ImportedAsync(tasks);
        var spec = SpecSection.Write(tasks.Get(5)!.Body, new SpecContent(["Keep it small."], [], null, []));
        tasks.Update(5, null, spec, "autopilot");
        source.Hold("t-1", "desk-2");
        await new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default);
        var state = new PoolStateStore(tasks.Workspace, "shop");
        state.Park("5", null, "The claim on the task in the task source is lost.", DateTimeOffset.UtcNow); // the run that was stopped

        source.Expire("t-1");
        var won = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.Equal([5], won.Reopened);
        Assert.Empty(state.Parked());
        Assert.Contains(new PoolService(tasks.Workspace, "shop").List(), e => e.WorkItemId == "5");
        Assert.Contains("Keep it small.", tasks.Get(5)!.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_task_a_step_check_found_lost_is_taken_back_without_a_parked_entry()
    {
        var tasks = Machine("a");
        var (_, _, source) = await ImportedAsync(tasks);
        SwitchSourceOn(tasks);
        source.Hold("t-1", "desk-2");
        Assert.False(await new SourceClaimGuard(tasks, _ => Client(source)).ConfirmAsync("5", null, wait: true, default));

        source.Expire("t-1");
        var won = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.Equal([5], won.Reopened);
        Assert.False(tasks.Get(5)!.Closed);
        Assert.True(await new SourceClaimGuard(tasks, _ => Client(source)).ConfirmAsync("5", null, wait: true, default));
    }

    [Fact]
    public async Task A_text_rewritten_here_is_kept_below_the_new_text_of_the_source()
    {
        var tasks = Machine("a");
        var (relay, _, source) = await ImportedAsync(tasks);
        tasks.Update(5, "My title", "Rewritten by the pool master.", "pool master");
        var keeper = new HttpClaimKeeper(tasks, Client(source), relay);

        await keeper.CheckAsync(default);
        Assert.Equal("Rewritten by the pool master.", tasks.Get(5)!.Body); // the source did not change

        source.Edits["t-1"] = Ready("t-1", 5) with { Body = "The shopper keeps products." };
        await keeper.CheckAsync(default);

        var task = tasks.Get(5)!;
        Assert.Equal("My title", task.Title);
        Assert.StartsWith("> The shopper keeps products.", task.Body, StringComparison.Ordinal);
        Assert.Contains("Rewritten by the pool master.", task.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("soon")]
    [InlineData("2001-01-01T00:00:00Z")]
    public async Task A_lease_that_cannot_be_read_or_has_passed_confirms_nothing(string? leaseUntil)
    {
        var tasks = Machine("a");
        var source = new FakeSource(Ready("t-1", 5)) { LeaseUntil = leaseUntil };

        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.Empty(report.Imported);
        Assert.Contains("leaseUntil", Assert.Single(report.Problems), StringComparison.Ordinal);
        Assert.Single(source.Posted, p => p.StartsWith("release t-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_lease_ends_at_the_earlier_of_what_was_asked_and_what_was_granted()
    {
        var tasks = Machine("a");
        var now = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var store = SourceClaimStore.For(tasks.Workspace, "shop");
        var source = new FakeSource { LeaseUntil = "2026-12-23T10:01:00Z" };

        await store.ClaimAsync(Client(source), "t-1", new SourceClock(now), default);
        Assert.Equal(now.AddMinutes(1), store.Get("t-1").Until);

        source.LeaseUntil = "2999-01-01T00:00:00Z";
        await store.ClaimAsync(Client(source), "t-1", new SourceClock(now), default);
        Assert.Equal(now.AddSeconds(Config().LeaseSeconds), store.Get("t-1").Until);
    }

    [Fact]
    public async Task Bad_items_of_the_list_are_left_out_one_by_one()
    {
        var tasks = Machine("a");
        var source = new RawSource("""
            [ null, 7, {"id":null,"number":1,"title":"a"}, {"id":"..","number":2,"title":"b"}, {"id":".","number":3,"title":"c"},
              {"id":"t-4","number":4,"title":"d","acceptance":[null]}, {"id":"t-5","number":5,"title":"e","dependsOn":[null]},
              {"id":"t-6","number":2147483647,"title":"f"}, {"id":"t-7","number":"x","title":"g"}, {"id":"t-8","number":8,"title":"Good"} ]
            """);
        var client = new HttpTaskSourceClient(new HttpClient(source), Config(), name => name == EnvName ? Token : null);

        var report = await new HttpIntakeAutomation(tasks, client).RunAsync(Config(), default);

        Assert.Equal([8], report.Imported);
        Assert.Equal(9, report.Problems.Count);
        Assert.Equal(["/tasks/t-8/claim"], source.Posts);
    }

    [Fact]
    public async Task A_claim_file_that_cannot_be_read_stops_the_source_and_forgets_nothing()
    {
        var tasks = Machine("a");
        var (relay, _, source) = await ImportedAsync(tasks);
        SwitchSourceOn(tasks);
        File.WriteAllText(ClaimFile(tasks), "{ broken");
        var calls = source.Requests.Count;

        await Assert.ThrowsAsync<SourceClaimsUnreadableException>(() => new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default));
        Assert.False(await new SourceClaimGuard(tasks, _ => Client(source)).ConfirmAsync("5", null, wait: true, default));
        var report = await Automation(tasks, source, Config()).RunAsync(Config(), default);

        Assert.Contains("claim file", report.Error, StringComparison.Ordinal);
        Assert.Equal("{ broken", File.ReadAllText(ClaimFile(tasks)));
        Assert.True(tasks.Close(5, "ann"));
        Assert.DoesNotContain(source.Requests.Skip(calls), r => r.Path.EndsWith("/claim", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_write_to_the_claim_file_waits_while_another_program_holds_it()
    {
        var tasks = Machine("a");
        var store = SourceClaimStore.For(tasks.Workspace, "shop");
        store.Update("t-1", s => s with { Asked = true });
        // Shared on purpose: only a writer that asks for the file alone is kept out by this.
        var held = new FileStream(ClaimFile(tasks) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);

        var write = Task.Run(() => store.Update("t-2", s => s with { Asked = true }));
        await Task.Delay(200); // pause-allowed: shows that the write does not go ahead while the lock is held
        Assert.False(write.IsCompleted);
        held.Dispose();
        await write.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["t-1", "t-2"], store.All().Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task With_settings_that_cannot_be_read_a_task_of_the_source_is_not_worked_on()
    {
        var tasks = Machine("a");
        var (_, _, source) = await ImportedAsync(tasks);
        SwitchSourceOn(tasks);
        var project = new Autopilot.Core.Workspace.ProjectRegistry(tasks.Workspace).Get("shop")!;
        File.WriteAllText(Autopilot.Core.Config.ConfigLoader.ConfigPath(project.RepositoryFolder, tasks.Workspace.ProjectFolder("shop")), "{ broken");

        Assert.False(await new SourceClaimGuard(tasks, _ => Client(source)).ConfirmAsync("5", null, wait: true, default));
        tasks.Add("Local");
        Assert.True(await new SourceClaimGuard(tasks, _ => Client(source)).ConfirmAsync("6", null, wait: true, default));
    }

    [Fact]
    public async Task A_renewal_that_ran_out_of_time_starts_the_next_one_with_the_tasks_it_did_not_reach()
    {
        var tasks = Machine("a");
        var source = new FakeSource(Ready("t-1", 5), Ready("t-2", 6));
        await Automation(tasks, source, Config()).RunAsync(Config(), default);
        using var limit = new CancellationTokenSource();
        var slow = new SlowClaim(source, "t-1", limit);
        var client = new HttpTaskSourceClient(new HttpClient(slow), Config(), name => name == EnvName ? Token : null);
        var keeper = new HttpClaimKeeper(tasks, client);

        await keeper.RenewAsync(limit.Token, CancellationToken.None);
        slow.Claimed.Clear();
        await keeper.RenewAsync(default);

        Assert.Equal(["t-2", "t-1"], slow.Claimed);
    }

    [Fact]
    public async Task The_leases_are_renewed_while_an_answer_is_triaged()
    {
        var tasks = Machine("a");
        var (_, _, source) = await ImportedAsync(tasks);
        SourceClaimStore.For(tasks.Workspace, "shop").Update("t-1", s => s with { Asked = true });
        source.Comments["t-1"] = [new SourceComment { Id = "c1", Author = "ann", Body = "Yes." }];
        var renewed = 0;
        var keeper = new HttpClaimKeeper(tasks, Client(source), hooks: new HttpClaimHooks
        {
            AwaitsAnswer = (_, _) => Task.FromResult(true),
            RenewEvery = TimeSpan.FromMilliseconds(50),
            Answered = async (_, token) =>
            {
                var before = source.Claims("t-1");
                for (var i = 0; i < 200 && source.Claims("t-1") == before; i++)
                {
                    await Task.Delay(50, token); // pause-allowed: waits for the renewal that runs beside the triage
                }

                renewed = source.Claims("t-1") - before;
            },
        });

        await keeper.CheckAsync(default);

        Assert.True(renewed > 0);
    }

    // Answers the ready list with a fixed text and every claim with a lease.
    private sealed class RawSource(string ready) : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Posts.Add(path[path.IndexOf("/tasks/", StringComparison.Ordinal)..]);
            }

            var body = request.Method == HttpMethod.Get ? ready : """{"leaseUntil":"2999-01-01T00:00:00Z"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    // The first claim of one task uses up the time of the run.
    private sealed class SlowClaim(FakeSource source, string slow, CancellationTokenSource limit) : DelegatingHandler(source)
    {
        public List<string> Claimed { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/');
            if (parts[^1] == "claim")
            {
                Claimed.Add(parts[^2]);
                if (parts[^2] == slow && !limit.IsCancellationRequested)
                {
                    limit.Cancel();
                    throw new OperationCanceledException(limit.Token);
                }
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
