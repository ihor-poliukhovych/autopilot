using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>Agent runs take the workspace sign-ins in turn and the run record names the one that ran it (ADR 0074).</summary>
public sealed class ClaudeSignInRotationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-rotation-" + Guid.NewGuid().ToString("N")[..12]);

    private Autopilot.Core.Workspace.Workspace Open() => new(Path.Combine(_root, "ws"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ClaudeSignIns Add(Autopilot.Core.Workspace.Workspace ws, params string[] names)
    {
        var signIns = new ClaudeSignIns(new WorkspaceSettings(ws));
        foreach (var name in names)
        {
            signIns.Add(name, Path.Combine(_root, name));
        }

        return signIns;
    }

    [Fact]
    public void With_no_sign_in_added_every_run_gets_the_default_one()
    {
        var rotation = new ClaudeSignInRotation(Open());

        Assert.Equal("default", rotation.Next().Name);
        Assert.Equal("default", rotation.Next().Name);
        Assert.Null(rotation.Next().ConfigFolder);
    }

    [Fact]
    public void Two_sign_ins_alternate()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var rotation = new ClaudeSignInRotation(ws);

        Assert.Equal(["one", "two", "one", "two"], Enumerable.Range(0, 4).Select(_ => rotation.Next().Name));
    }

    [Fact]
    public void The_turn_is_shared_by_every_rotation_over_the_workspace()
    {
        var ws = Open();
        Add(ws, "one", "two", "three");

        Assert.Equal("one", new ClaudeSignInRotation(ws).Next().Name);
        Assert.Equal("two", new ClaudeSignInRotation(Open()).Next().Name);
        Assert.Equal("three", new ClaudeSignInRotation(ws).Next().Name);
    }

    [Fact]
    public void A_removed_sign_in_starts_the_turn_at_the_first_again()
    {
        var ws = Open();
        var signIns = Add(ws, "one", "two", "three");
        var rotation = new ClaudeSignInRotation(ws);
        rotation.Next();
        rotation.Next();
        signIns.Remove("two");

        Assert.Equal("one", rotation.Next().Name);
        Assert.Equal("three", rotation.Next().Name);
    }

    [Fact]
    public void Find_gives_the_named_sign_in_without_moving_the_turn()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var rotation = new ClaudeSignInRotation(ws);

        Assert.Equal("two", rotation.Find("two")!.Name);
        Assert.Null(rotation.Find("gone"));
        Assert.Equal("default", rotation.Find("default")!.Name);
        Assert.Equal("one", rotation.Next().Name);
    }

    [Fact]
    public void A_run_record_names_its_sign_in()
    {
        var store = new AgentRunStore(Open(), "p");
        var at = DateTimeOffset.UtcNow;
        var named = store.Start("1", AgentRunRoles.Builder, null, null, null, at);
        store.Finish(named, at, true, TokenUsage.Zero, null, null, null, signIn: "two");
        var unnamed = store.Start("1", AgentRunRoles.Reviewer, null, null, null, at.AddSeconds(1));
        store.Finish(unnamed, at, true, TokenUsage.Zero, null, null, null);

        var runs = store.ForTask("1");

        Assert.Equal("two", runs[0].SignIn);
        Assert.Null(runs[1].SignIn);
    }

    [Fact]
    public void A_sign_in_at_its_limit_is_skipped_until_its_reset()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var rotation = new ClaudeSignInRotation(ws, clock);

        rotation.MarkLimited("one", clock.GetUtcNow().AddHours(2), "limit");

        Assert.Equal(["two", "two", "two"], Enumerable.Range(0, 3).Select(_ => rotation.Next().Name));
        Assert.True(rotation.AnyAvailable());
        Assert.Null(rotation.EarliestReset());
        clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1));
        Assert.Equal(["one", "two"], Enumerable.Range(0, 2).Select(_ => rotation.Next().Name));
    }

    [Fact]
    public void When_every_sign_in_is_out_the_earliest_reset_is_given_and_the_one_that_returns_first_is_taken()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var rotation = new ClaudeSignInRotation(ws, clock);

        rotation.MarkLimited("one", clock.GetUtcNow().AddHours(5), "limit");
        rotation.MarkLimited("two", clock.GetUtcNow().AddHours(3), "limit");

        Assert.False(rotation.AnyAvailable());
        Assert.Equal(clock.GetUtcNow().AddHours(3), rotation.EarliestReset());
        Assert.Equal("two", rotation.Next().Name);
    }

    [Fact]
    public void A_lost_login_stays_out_until_cleared_and_marks_do_nothing_with_no_sign_in_added()
    {
        var ws = Open();
        var none = new ClaudeSignInRotation(ws);
        none.MarkLimited("default", null, "limit");
        none.MarkLost("default", "lost");
        Assert.Empty(none.Out());
        Assert.True(none.AnyAvailable());

        Add(ws, "one", "two");
        var rotation = new ClaudeSignInRotation(ws);
        rotation.MarkLost("one", "lost");

        Assert.Equal(["two", "two"], Enumerable.Range(0, 2).Select(_ => rotation.Next().Name));
        Assert.Null(rotation.EarliestReset());
        rotation.ClearLostLogin("one");
        Assert.Empty(rotation.Out());
    }

    [Fact]
    public void A_run_that_worked_puts_its_sign_in_back()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var rotation = new ClaudeSignInRotation(ws);
        rotation.MarkLimited("one", DateTimeOffset.UtcNow.AddHours(1), "limit");

        rotation.MarkWorking("one");

        Assert.Empty(rotation.Out());
    }

    // ---- The usage that is left chooses the sign-in (ADR 0330) ----

    private static string UsageText(double session, double week) =>
        $"Current session: {session}% used · 40m of 5h · resets Dec 30, 1:20am (Europe/Warsaw)\n"
        + $"Current week (all models): {week}% used · day 2 of 7 · resets Jan 4, 2027, 9pm (Europe/Warsaw)\n";

    private static Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock() =>
        new(new DateTimeOffset(2026, 12, 30, 0, 10, 0, TimeSpan.Zero));

    private static ClaudeSignInUsageReader Reader(
        Autopilot.Core.Workspace.Workspace ws, TimeProvider clock, Func<string, ClaudeUsageAnswer> answer, Func<DateTimeOffset?>? fetched = null, List<string>? warnings = null, List<string>? asked = null) =>
        new(ws, (signIn, _) => { asked?.Add(signIn.Name); return Task.FromResult(answer(signIn.Name)); }, clock,
            _ => fetched is null ? clock.GetUtcNow() : fetched(), warnings is null ? null : warnings.Add);

    [Fact]
    public void The_two_lines_of_the_usage_text_give_percents_and_reset_times_and_nothing_else_is_read()
    {
        var reading = ClaudeUsageParser.Parse(UsageText(19, 7), new DateTimeOffset(2026, 12, 30, 0, 10, 0, TimeSpan.Zero))!;

        Assert.Equal(19, reading.SessionPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 0, 20, 0, TimeSpan.Zero), reading.SessionResetsAt);
        Assert.Equal(7, reading.WeekPercent);
        Assert.Equal(new DateTimeOffset(2027, 1, 4, 20, 0, 0, TimeSpan.Zero), reading.WeekResetsAt);
        Assert.Null(ClaudeUsageParser.Parse("Usage is shown in a new format\n", DateTimeOffset.UtcNow));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1782000000000), ClaudeUsageParser.FetchedAt("""{"cachedUsageUtilization":{"fetchedAtMs":1782000000000,"utilization":{}}}"""));
        Assert.Null(ClaudeUsageParser.FetchedAt("""{"other":1}"""));
    }

    [Fact]
    public async Task With_90_and_7_percent_of_the_week_used_clearly_more_than_half_of_the_new_runs_go_to_the_second_sign_in()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = Clock();
        await Reader(ws, clock, name => new ClaudeUsageAnswer(UsageText(10, name == "one" ? 90 : 7), false, 0)).RefreshAsync(default);
        var rotation = new ClaudeSignInRotation(ws, clock, new Random(7));

        var picks = Enumerable.Range(0, 400).Select(_ => rotation.Next().Name).ToList();

        Assert.InRange(picks.Count(n => n == "two"), 300, 400);
        Assert.Contains("one", picks);
        Assert.Equal(7, rotation.UsageStates()["two"].Row!.Reading.WeekPercent);

        ClaudeSignInUsageReader.Forget(ws, "two");
        Assert.DoesNotContain("two", ClaudeSignInUsageReader.Rows(ws, ["one", "two"]).Keys);
    }

    [Fact]
    public async Task A_sign_in_at_95_percent_gets_no_new_run_while_another_has_room_and_gets_runs_again_after_its_reset()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = Clock();
        await Reader(ws, clock, name => new ClaudeUsageAnswer(UsageText(name == "one" ? 95 : 10, 20), false, 0)).RefreshAsync(default);
        var rotation = new ClaudeSignInRotation(ws, clock, new Random(1));

        Assert.All(Enumerable.Range(0, 20), _ => Assert.Equal("two", rotation.Next().Name));
        Assert.Equal("session", rotation.UsageStates()["one"].Blocked);

        clock.Advance(TimeSpan.FromMinutes(11)); // past 1:20am Warsaw, the reading is still not old
        Assert.Null(rotation.UsageStates()["one"].Blocked);
        Assert.Contains("one", Enumerable.Range(0, 20).Select(_ => rotation.Next().Name));
    }

    [Fact]
    public async Task When_every_sign_in_is_above_the_limit_the_sign_ins_take_turns_until_claude_code_reports_the_limit()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = Clock();
        await Reader(ws, clock, _ => new ClaudeUsageAnswer(UsageText(10, 97), false, 0)).RefreshAsync(default);
        var rotation = new ClaudeSignInRotation(ws, clock);

        Assert.Equal(["one", "two", "one", "two"], Enumerable.Range(0, 4).Select(_ => rotation.Next().Name));

        rotation.MarkLimited("one", clock.GetUtcNow().AddHours(1), "limit");
        Assert.Equal(["two", "two"], Enumerable.Range(0, 2).Select(_ => rotation.Next().Name));
    }

    [Fact]
    public async Task An_old_reading_unreadable_text_and_a_time_out_fall_back_to_turns_with_one_warning_each_and_nothing_stops()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = Clock();
        var warnings = new List<string>();
        var fetched = clock.GetUtcNow();
        var mode = "good";
        var reader = Reader(ws, clock, name => mode switch
        {
            "garbage" => new ClaudeUsageAnswer("Usage has a new layout", false, 0),
            "timeout" => new ClaudeUsageAnswer(string.Empty, true, -1),
            _ => new ClaudeUsageAnswer(UsageText(10, name == "one" ? 90 : 7), false, 0),
        }, () => fetched, warnings);
        var rotation = new ClaudeSignInRotation(ws, clock, new Random(3));

        await reader.RefreshAsync(default);
        Assert.True(rotation.UsageStates()["one"].Current);

        // Claude Code answers from its cache: the text is the same, fetchedAtMs stays 16 minutes behind.
        clock.Advance(TimeSpan.FromMinutes(16));
        await reader.RefreshAsync(default);
        await reader.RefreshAsync(default); // not due again: nothing more is said
        var states = rotation.UsageStates();
        Assert.False(states["one"].Current);
        Assert.Contains("older than", states["one"].Row!.Error);
        Assert.Equal(2, warnings.Count); // one per sign-in
        Assert.Equal(["one", "two", "one", "two"], Enumerable.Range(0, 4).Select(_ => rotation.Next().Name));

        foreach (var failure in new[] { "garbage", "timeout" })
        {
            mode = failure;
            warnings.Clear();
            for (var i = 0; i < 2; i++)
            {
                clock.Advance(ClaudeSignInUsageReader.Interval + TimeSpan.FromSeconds(1));
                await reader.RefreshAsync(default);
            }

            Assert.Equal(2, warnings.Count); // the second failure of the same kind is not told again
            Assert.NotNull(rotation.UsageStates()["one"].Row!.Error);
            Assert.False(rotation.UsageStates()["one"].Current);
            Assert.Equal(2, new HashSet<string>(Enumerable.Range(0, 6).Select(_ => rotation.Next().Name)).Count);
        }
    }

    [Fact]
    public async Task The_usage_is_read_once_per_interval_for_the_workspace_also_with_several_pools()
    {
        var ws = Open();
        Add(ws, "one", "two");
        var clock = Clock();
        var asked = new List<string>();
        var first = Reader(ws, clock, _ => new ClaudeUsageAnswer(UsageText(10, 10), false, 0), asked: asked);
        var second = Reader(Open(), clock, _ => new ClaudeUsageAnswer(UsageText(10, 10), false, 0), asked: asked);

        await Task.WhenAll(first.RefreshAsync(default), second.RefreshAsync(default));
        Assert.Equal(2, asked.Count);

        clock.Advance(TimeSpan.FromMinutes(4));
        await first.RefreshAsync(default);
        await second.RefreshAsync(default);
        Assert.Equal(2, asked.Count);

        clock.Advance(TimeSpan.FromMinutes(2));
        await second.RefreshAsync(default);
        await first.RefreshAsync(default);
        Assert.Equal(4, asked.Count);
    }

    [Fact]
    public async Task With_one_sign_in_nothing_is_read_and_the_choice_does_not_look_at_usage()
    {
        var ws = Open();
        Add(ws, "one");
        var asked = new List<string>();
        var reader = Reader(ws, Clock(), _ => new ClaudeUsageAnswer(UsageText(99, 99), false, 0), asked: asked);

        Assert.Equal(0, await reader.RefreshAsync(default));
        Assert.Equal("one", new ClaudeSignInRotation(ws, Clock()).Next().Name);
        Assert.Empty(asked);
    }
}
