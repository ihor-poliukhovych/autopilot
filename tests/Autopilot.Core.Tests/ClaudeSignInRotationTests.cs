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
}
