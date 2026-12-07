using System.Net;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>
/// "Run pool" while the pool is paused (D-049): a person pause turns the button into "Resume and run", which lifts the
/// pause and starts; a timed pause (usage limit) disables it until its time and says why. The server never starts a run
/// that would stop at once without saying so.
/// </summary>
public sealed class PoolRunPauseTests
{
    private static async Task<UiFixture> WithPoolAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "A", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/pool", new { id = "1" });
        return ui;
    }

    [Fact]
    public async Task A_plain_run_during_a_person_pause_is_refused_with_the_reason()
    {
        await using var ui = await WithPoolAsync();
        new PoolStateStore(ui.Workspace, "demo").PauseByPerson(DateTimeOffset.UtcNow);

        var (status, body) = await ui.PostAsync("/api/projects/demo/pool/run", new { });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("paused by a person", body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Resume_and_run_lifts_a_person_pause_and_starts()
    {
        await using var ui = await WithPoolAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.PauseByPerson(DateTimeOffset.UtcNow);

        var (status, body) = await ui.PostAsync("/api/projects/demo/pool/run", new { resume = true });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("pid").GetInt32() > 0);
        Assert.Null(state.CurrentPause());
        Assert.Single(ui.Launcher.Launched);
    }

    [Fact]
    public async Task A_run_during_a_usage_limit_pause_is_refused_until_its_time_even_with_resume()
    {
        await using var ui = await WithPoolAsync();
        var until = DateTimeOffset.UtcNow.AddHours(2);
        new PoolStateStore(ui.Workspace, "demo").Pause("the subscription's usage limit is reached", until, DateTimeOffset.UtcNow);

        var (status, body) = await ui.PostAsync("/api/projects/demo/pool/run", new { resume = true });

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = body.GetProperty("error").GetString()!;
        Assert.Contains("Paused until", error, StringComparison.Ordinal);
        Assert.Contains("usage limit", error, StringComparison.Ordinal);
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public void The_button_reads_Resume_and_run_for_a_person_pause_and_waits_for_a_usage_limit()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { runPoolButton } = await import('./poolrun.js');
            const now = new Date('2026-11-29T20:00:00');
            const person = runPoolButton(3, { reason: 'Paused by a person', retryAt: null }, now);
            const limit = runPoolButton(3, { reason: "the subscription's usage limit is reached", retryAt: new Date('2026-11-29T22:10:00').toISOString() }, now);
            const over = runPoolButton(3, { reason: "the subscription's usage limit is reached", retryAt: new Date('2026-11-29T19:00:00').toISOString() }, now);
            const free = runPoolButton(3, null, now);
            console.log(JSON.stringify({ person, limit, over, free }));
            """);
        if (r is not { } v) return;
        var person = v.GetProperty("person");
        Assert.Equal("Resume and run", person.GetProperty("label").GetString());
        Assert.True(person.GetProperty("resume").GetBoolean());
        Assert.False(person.GetProperty("attrs").GetProperty("disabled").GetBoolean());

        var limit = v.GetProperty("limit");
        Assert.Equal("Run pool", limit.GetProperty("label").GetString());
        Assert.True(limit.GetProperty("attrs").GetProperty("disabled").GetBoolean());
        Assert.Equal("Paused until 22:10: the subscription's usage limit is reached", limit.GetProperty("hint").GetProperty("text").GetString());

        Assert.False(v.GetProperty("over").GetProperty("attrs").GetProperty("disabled").GetBoolean());
        Assert.Equal("Run pool", v.GetProperty("free").GetProperty("label").GetString());
        Assert.False(v.GetProperty("free").GetProperty("resume").GetBoolean());
    }

    [Fact]
    public void Pause_now_is_a_person_pause_too_so_the_run_button_resumes_and_runs()
    {
        // #858: after "Pause now" the button read "Run pool" and the server refused it: only the exact reason matched.
        var r = PipelineLiveStepsTests.RunNode("""
            const { runPoolButton } = await import('./poolrun.js');
            const now = new Date('2026-11-29T20:00:00');
            const byReason = runPoolButton(3, { reason: 'Paused by a person, running tasks stopped', retryAt: null }, now);
            const byFlag = runPoolButton(3, { reason: 'something else', stopsRunning: true, retryAt: null }, now);
            console.log(JSON.stringify({ byReason, byFlag }));
            """);
        if (r is not { } v) return;
        foreach (var name in new[] { "byReason", "byFlag" })
        {
            Assert.Equal("Resume and run", v.GetProperty(name).GetProperty("label").GetString());
            Assert.True(v.GetProperty(name).GetProperty("resume").GetBoolean());
            Assert.Equal("bt p", v.GetProperty(name).GetProperty("attrs").GetProperty("class").GetString());
        }
    }
}
