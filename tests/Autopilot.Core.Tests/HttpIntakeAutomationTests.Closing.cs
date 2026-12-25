using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Intake;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0261: finished work is not offered again, a refused token loses nothing, and a person's own marker stays theirs.</summary>
public sealed partial class HttpIntakeAutomationTests
{
    private static string Kind(string posted) => posted.Split(' ')[0];

    [Theory]
    [InlineData("run")]
    [InlineData("event")]
    public async Task A_close_of_a_task_that_published_keeps_the_claim_and_the_release_in_main_is_still_sent(string published)
    {
        var tasks = Machine("a");
        var (_, log, source) = await ImportedAsync(tasks);
        var relay = RelayFor(tasks, log, source);
        if (published == "run")
        {
            new RunStore(tasks.Workspace, "shop").Record(new ImplementResult("5", ImplementOutcome.Published, "ok", "autopilot/5", "local", new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        }
        else
        {
            log.Record(TaskEventNames.PullRequest, 5, "run-1");
        }

        await relay.RunAsync(default);
        tasks.Close(5, "ann");
        await new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default);
        Assert.DoesNotContain(source.Posted, p => Kind(p) == "release");

        source.Expire("t-1"); // nothing renews the lease of a closed task: the next call is answered 409 once
        source.Posted.Clear();
        log.Record(TaskEventNames.Released, 5, "abc123");
        await relay.RunAsync(default);

        Assert.Equal(["events", "release"], source.Posted.Select(Kind)); // the release that follows "released", no other
        Assert.Contains("\"released\"", source.Posted[0], StringComparison.Ordinal);
        Assert.DoesNotContain("A person closed", source.Posted[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_close_of_a_task_whose_runs_published_nothing_gives_the_claim_back()
    {
        var tasks = Machine("a");
        var (_, log, source) = await ImportedAsync(tasks);
        var relay = RelayFor(tasks, log, source);
        new RunStore(tasks.Workspace, "shop").Record(new ImplementResult("5", ImplementOutcome.Rejected, "no", "autopilot/5"), DateTimeOffset.UtcNow);

        tasks.Close(5, "ann");
        await new HttpClaimKeeper(tasks, Client(source), relay).CheckAsync(default);

        Assert.Equal("release", Kind(Assert.Single(source.Posted)));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task A_refused_token_uses_up_no_try_and_everything_arrives_in_order_later(int status)
    {
        var tasks = Machine("a");
        var (_, log, source) = await ImportedAsync(tasks);
        var said = new List<string>();
        var outbox = new SyncOutbox(Path.Combine(tasks.Workspace.ProjectFolder("shop"), "source-outbox"));
        var relay = new HttpEventRelay(log, outbox, Client(source), claims: SourceClaimStore.For(tasks.Workspace, "shop"), tasks: tasks) { Say = said.Add };
        log.Record(TaskEventNames.Started, 5, "run-1");
        log.Record(TaskEventNames.PullRequest, 5, "run-1");
        source.TokenRefused = status;

        for (var i = 0; i < HttpEventRelay.MaxRefusals + 2; i++)
        {
            await relay.RunAsync(default);
        }

        Assert.Empty(source.Posted);
        Assert.Contains(EnvName, relay.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, relay.Problem, StringComparison.Ordinal);
        Assert.Equal(relay.Problem, said[^1]);
        Assert.All(outbox.Pending(), i => Assert.Equal(0, i.Attempts));

        source.TokenRefused = null;
        await relay.RunAsync(default);

        Assert.Null(relay.Problem);
        Assert.Equal(2, source.Posted.Count);
        Assert.Contains("\"started\"", source.Posted[0], StringComparison.Ordinal);
        Assert.Contains("\"pull-request\"", source.Posted[1], StringComparison.Ordinal);
    }

    [Fact]
    public void With_the_source_off_a_rule_that_says_the_marker_is_the_persons_own_text()
    {
        var settings = new SyncWriteBackConfig
        {
            Mode = WriteBackModes.On,
            Events = new Dictionary<string, WriteBackRule> { [SyncEvents.Released] = new WriteBackRule { Comment = FinalCommentConfig.Marker } },
        };

        Assert.False(settings.Resolve(SyncEvents.Released)!.BuiltInComment);
        var withSource = settings.WithTaskSource(HttpIntakeAutomation.SystemName);
        Assert.False(withSource.For("github").Resolve(SyncEvents.Released)!.BuiltInComment);
        Assert.True(withSource.For(HttpIntakeAutomation.SystemName).Resolve(SyncEvents.Released)!.BuiltInComment);
    }
}
