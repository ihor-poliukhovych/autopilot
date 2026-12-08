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
        var named = store.Start("1", AgentRunRoles.Implementer, null, null, null, at);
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
}
