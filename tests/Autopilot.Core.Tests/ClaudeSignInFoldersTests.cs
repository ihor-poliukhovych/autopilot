using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>The folders of the sign-ins the UI adds, the one place a config folder is deleted, and the default kept in the list (task 850, ADR 0074).</summary>
public sealed class ClaudeSignInFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-folders-" + Guid.NewGuid().ToString("N")[..12]);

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

    private static string Make(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), "{}");
        return folder;
    }

    [Fact]
    public void A_folder_is_owned_only_when_it_is_strictly_inside_the_sign_ins_root()
    {
        var folders = new ClaudeSignInFolders(Open());
        var inside = folders.FolderFor("account-1");

        Assert.True(folders.IsOwned(inside));
        Assert.False(folders.IsOwned(folders.Root));
        Assert.False(folders.IsOwned(folders.Root + "-evil"));
        Assert.False(folders.IsOwned(Path.Combine(folders.Root + "-evil", "x")));
        Assert.False(folders.IsOwned(Path.Combine(folders.Root, "..", "other")));
        Assert.False(folders.IsOwned(Path.Combine(_root, "elsewhere")));
        Assert.False(folders.IsOwned("relative/path"));
        Assert.False(folders.IsOwned(null));
    }

    [Fact]
    public void Remove_deletes_the_folder_inside_the_root_and_never_one_outside_it()
    {
        var folders = new ClaudeSignInFolders(Open(), () => null);
        var owned = Make(folders.FolderFor("account-1"));
        var outside = Make(Path.Combine(_root, "my-own-claude-folder"));
        var sibling = Make(folders.Root + "-evil");
        var traversal = Path.Combine(folders.Root, "..", "my-own-claude-folder");

        Assert.True(folders.TryDelete(owned));
        Assert.False(Directory.Exists(owned));
        Assert.False(folders.TryDelete(outside));
        Assert.False(folders.TryDelete(sibling));
        Assert.False(folders.TryDelete(traversal));
        Assert.False(folders.TryDelete(folders.Root));
        Assert.False(folders.TryDelete(Path.GetPathRoot(_root)));
        Assert.True(File.Exists(Path.Combine(outside, ".credentials.json")));
        Assert.True(Directory.Exists(sibling));
        Assert.True(Directory.Exists(folders.Root));
    }

    [Fact]
    public void The_config_folder_of_this_process_is_never_deleted_even_inside_the_root()
    {
        var workspace = Open();
        var inside = Make(new ClaudeSignInFolders(workspace).FolderFor("account-1"));
        var folders = new ClaudeSignInFolders(workspace, () => inside);

        Assert.False(folders.TryDelete(inside));
        Assert.True(Directory.Exists(inside));
    }

    [Fact]
    public void A_folder_that_is_missing_is_not_an_error()
    {
        var folders = new ClaudeSignInFolders(Open(), () => null);

        Assert.False(folders.TryDelete(folders.FolderFor("account-9")));
    }

    [Fact]
    public void A_sign_in_name_that_could_leave_the_root_is_refused()
    {
        var folders = new ClaudeSignInFolders(Open());

        Assert.Throws<ArgumentException>(() => folders.FolderFor(".."));
        Assert.Throws<ArgumentException>(() => folders.FolderFor("../x"));
        Assert.Throws<ArgumentException>(() => folders.FolderFor("a/b"));
    }

    [Fact]
    public void The_next_name_is_the_first_free_account_number()
    {
        Assert.Equal("account-1", ClaudeSignInFolders.NextName(["default"]));
        Assert.Equal("account-3", ClaudeSignInFolders.NextName(["default", "account-1", "account-2"]));
    }

    [Fact]
    public void Adding_the_first_sign_in_keeps_the_default_one_in_the_rotation()
    {
        var ws = Open();
        var signIns = new ClaudeSignIns(new WorkspaceSettings(ws));
        var rotation = new ClaudeSignInRotation(ws);

        signIns.AddKeepingDefault("account-1", new ClaudeSignInFolders(ws).FolderFor("account-1"));

        Assert.Equal(["default", "account-1"], signIns.List().Select(s => s.Name));
        Assert.Equal(["default", "account-1", "default"], new[] { rotation.Next().Name, rotation.Next().Name, rotation.Next().Name });
        // The default one can be at its limit like any other.
        rotation.MarkLimited("default", DateTimeOffset.UtcNow.AddHours(1), "limit");
        Assert.Equal("account-1", rotation.Next().Name);
        Assert.Contains("default", rotation.Out().Keys);
    }

    [Fact]
    public void Removing_the_last_added_sign_in_goes_back_to_the_default_alone()
    {
        var ws = Open();
        var signIns = new ClaudeSignIns(new WorkspaceSettings(ws));
        signIns.AddKeepingDefault("account-1", Path.Combine(_root, "a1"));

        Assert.True(signIns.Remove("account-1"));
        Assert.False(signIns.Remove("default"));

        Assert.Equal(["default"], signIns.List().Select(s => s.Name));
        Assert.False(signIns.IncludesDefault);
    }

    [Fact]
    public void Adding_a_second_sign_in_does_not_change_whether_the_default_is_kept()
    {
        var ws = Open();
        var signIns = new ClaudeSignIns(new WorkspaceSettings(ws));
        signIns.Add("one", Path.Combine(_root, "one"));

        signIns.AddKeepingDefault("two", Path.Combine(_root, "two"));

        Assert.Equal(["one", "two"], signIns.List().Select(s => s.Name));
    }

    [Fact]
    public void Last_use_is_the_latest_run_start_of_each_sign_in()
    {
        var ws = Open();
        new ClaudeSignIns(new WorkspaceSettings(ws)).AddKeepingDefault("account-1", Path.Combine(_root, "a1"));
        var store = new AgentRunStore(ws, "p");
        var early = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var late = early.AddHours(5);
        foreach (var (at, name) in new[] { (early, "default"), (late, "default"), (early.AddHours(2), "account-1") })
        {
            var id = store.Start("t1", AgentRunRoles.Implementer, 1, 1, null, at);
            store.Finish(id, at.AddMinutes(1), true, TokenUsage.Zero, null, null, null, signIn: name);
        }

        var last = new ClaudeSignInRotation(ws).LastUse();

        Assert.Equal(late, last["default"]);
        Assert.Equal(early.AddHours(2), last["account-1"]);
    }
}
