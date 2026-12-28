using System.Reflection;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;
using Autopilot.Core.Research;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Research;

/// <summary>ADR 0117: a research run reads only the private folders a person approved, read only, and fails clearly for the others.</summary>
public sealed class ResearchPrivateFolderTests : IDisposable
{
    // A path the task text can name: a drive path on Windows, a path under /home or /Users elsewhere.
    private readonly string _root = Path.Combine(NamableBase(), "ap-research-private-" + Guid.NewGuid().ToString("N")[..8]);

    // The profile folder when it lies under /home or /Users; under another profile (the gate uses /tmp/...) /var/tmp,
    // which the rule also names and anyone may write. /tmp itself is deliberately not a named folder.
    private static string NamableBase()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.GetTempPath();
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        return profile.StartsWith("/home/", StringComparison.Ordinal) || profile.StartsWith("/Users/", StringComparison.Ordinal)
            ? profile
            : "/var/tmp";
    }

    private readonly Workspace.Workspace _workspace;
    private readonly string _notes;

    public ResearchPrivateFolderTests()
    {
        _workspace = new Workspace.Workspace(Path.Combine(_root, "ws"));
        _notes = Path.Combine(_root, "notes");
        Directory.CreateDirectory(_notes);
        File.WriteAllText(Path.Combine(_notes, "a.txt"), "private");
        Directory.CreateDirectory(Path.Combine(_root, "repo"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private sealed class FakeRunner : IAgentRunner
    {
        public AgentRunRequest? Request { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Request = request;
            var json = JsonSerializer.SerializeToElement(new { report = "r", unreadSources = Array.Empty<string>(), proposals = Array.Empty<object>() });
            return Task.FromResult(new AgentRunResult(true, string.Empty, json, 1, new TokenUsage(0, 0, 0, 0), TimeSpan.Zero, null, null));
        }
    }

    private ResearchFolderApprovalStore Store(string project = "p") => new(_workspace, project);

    private ResearchRunner Runner(FakeRunner fake, IApprovedResearchFolders? approved) =>
        new(fake, Path.Combine(_root, "repo"), Path.Combine(_root, "research"), Path.Combine(_root, "runs"), approvedFolders: approved);

    private static bool Allowed(ToolPolicy policy, string tool, object input) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), policy, 1).Allowed;

    // The policy the hook gets for this request: the same fields ClaudeRunFileWriter.BuildPolicy copies.
    private ToolPolicy PolicyOf(AgentRunRequest request) => new(
        request.Role, request.WorkingDirectory, request.RoleConfig.AllowedTools, request.WritablePaths, [], request.RoleConfig.AllowedCommands,
        request.RoleConfig.MaxToolCalls, Path.Combine(_root, "counter"), ReadOnlyFolders: request.ReadOnlyFolders is { Count: > 0 } r ? r : null);

    [Fact]
    public async Task An_approved_folder_is_readable_by_the_research_run_and_never_writable()
    {
        Store().Add(_notes, "me", DateTimeOffset.UtcNow);
        var fake = new FakeRunner();

        await Runner(fake, Store()).RunAsync("7", "Read my notes", "Compare with " + Path.Combine(_notes, "a.txt") + " please.");

        Assert.Equal([_notes], fake.Request!.ReadOnlyFolders);
        Assert.Equal(AgentRole.Research, fake.Request.Role);
        Assert.Contains(_notes, fake.Request.Prompt, StringComparison.Ordinal);
        var policy = PolicyOf(fake.Request);
        var file = Path.Combine(_notes, "a.txt");
        Assert.True(Allowed(policy, "Read", new { file_path = file }));
        Assert.True(Allowed(policy, "Grep", new { pattern = "private", path = _notes }));
        Assert.True(Allowed(policy, "Glob", new { pattern = "*.txt", path = _notes }));
        Assert.False(Allowed(policy, "Write", new { file_path = file, content = "x" }));
        Assert.False(Allowed(policy, "Edit", new { file_path = file, old_string = "a", new_string = "b" }));
        Assert.False(Allowed(policy, "Bash", new { command = "cat " + file }));
        Assert.False(Allowed(policy, "Read", new { file_path = Path.Combine(_root, "ws", Workspace.Workspace.DatabaseFileName) }));
    }

    [Fact]
    public async Task A_task_that_names_an_unapproved_folder_fails_before_the_run_starts_with_a_clear_error()
    {
        var fake = new FakeRunner();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(fake, Store()).RunAsync("8", "Read notes", "See " + _notes));

        Assert.Contains("no person approved", ex.Message, StringComparison.Ordinal);
        Assert.Contains(_notes, ex.Message, StringComparison.Ordinal);
        Assert.Contains("research-folder add", ex.Message, StringComparison.Ordinal);
        Assert.Null(fake.Request);
    }

    [Fact]
    public async Task Without_any_store_a_named_private_folder_fails_too_and_an_unnamed_run_gets_no_folder()
    {
        var fake = new FakeRunner();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(fake, null).RunAsync("9", "T", "See " + _notes));

        Store().Add(_notes, "me", DateTimeOffset.UtcNow);
        await Runner(fake, Store()).RunAsync("10", "A task that names nothing", "Look at https://example.com/a/b and /api/orders.");

        Assert.Null(fake.Request!.ReadOnlyFolders);
        Assert.DoesNotContain("approved these folders", fake.Request.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_the_approved_folders_the_task_names_are_passed_and_another_project_approval_does_not_count()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        Store().Add(_notes, "me", DateTimeOffset.UtcNow);
        Store().Add(other, "me", DateTimeOffset.UtcNow);
        var fake = new FakeRunner();

        await Runner(fake, Store()).RunAsync("11", "T", _notes);
        Assert.Equal([_notes], fake.Request!.ReadOnlyFolders);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(new FakeRunner(), Store("another")).RunAsync("12", "T", _notes));
    }

    [Fact]
    public async Task A_link_inside_an_approved_folder_is_refused_whatever_it_points_to()
    {
        Directory.CreateDirectory(_workspace.Root);
        var dbLike = Path.Combine(_workspace.Root, "secret.txt");
        File.WriteAllText(dbLike, "secret");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "o.txt"), "o");
        var fileLink = Path.Combine(_notes, "to-secret.txt");
        var dirLink = Path.Combine(_notes, "to-outside");
        try
        {
            File.CreateSymbolicLink(fileLink, dbLike);
            Directory.CreateSymbolicLink(dirLink, outside);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // Creating a link needs a privilege here.
        }

        Store().Add(_notes, "me", DateTimeOffset.UtcNow);
        var fake = new FakeRunner();
        await Runner(fake, Store()).RunAsync("14", "T", _notes);
        var policy = PolicyOf(fake.Request!);

        Assert.True(Allowed(policy, "Read", new { file_path = Path.Combine(_notes, "a.txt") }));
        Assert.False(Allowed(policy, "Read", new { file_path = fileLink }));
        Assert.False(Allowed(policy, "Read", new { file_path = Path.Combine(dirLink, "o.txt") }));
        Assert.False(Allowed(policy, "Grep", new { pattern = "o", path = dirLink }));
    }

    [Fact]
    public async Task A_folder_outside_the_approved_one_is_denied_even_next_to_it()
    {
        Store().Add(_notes, "me", DateTimeOffset.UtcNow);
        var sibling = _notes + "-secret";
        Directory.CreateDirectory(sibling);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(new FakeRunner(), Store()).RunAsync("13", "T", sibling));
    }

    [Fact]
    public void Nothing_that_an_agent_runs_can_add_an_approval()
    {
        // The runner gets a read-only view: its interface has no way to write.
        Assert.Equal(["List"], typeof(IApprovedResearchFolders).GetMethods().Select(m => m.Name).Order().ToArray());

        // Only the store, the one CLI command and the pool startup that reads it mention the store: not the pool master, not the web.
        var src = SourceFolder();
        var users = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && File.ReadAllText(f).Contains("ResearchFolderApprovalStore", StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f)!)
            .Order()
            .ToArray();
        Assert.Equal(["PoolUnattendedCommands.cs", "ResearchFolderApprovals.cs", "WorkspaceCommand.cs"], users);

        // A shell an agent may use cannot run the command, and no file tool reaches the workspace database.
        var policy = new ToolPolicy(AgentRole.Implementer, Path.Combine(_root, "repo"), ["Read", "Bash", "Write", "Edit"], ["**"], [], ["dotnet build", "git status"], 50, Path.Combine(_root, "counter"));
        Assert.False(Allowed(policy, "Bash", new { command = $"autopilot workspace research-folder add {_notes} --project p" }));
        Assert.False(Allowed(policy, "Write", new { file_path = Path.Combine(_root, "ws", Workspace.Workspace.DatabaseFileName), content = "x" }));
    }

    [Fact]
    public void The_store_refuses_a_relative_path_a_missing_folder_a_root_and_the_workspace()
    {
        Directory.CreateDirectory(_workspace.Root);
        var store = Store();

        Assert.Throws<ArgumentException>(() => store.Add("notes", "me", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => store.Add(Path.Combine(_root, "missing"), "me", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => store.Add(Path.GetPathRoot(_root)!, "me", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => store.Add(_workspace.Root, "me", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => store.Add(_root, "me", DateTimeOffset.UtcNow));
        Assert.Empty(store.Approvals());
    }

    [Fact]
    public void An_approval_is_listed_survives_a_new_store_and_is_withdrawn()
    {
        Store().Add(_notes + Path.DirectorySeparatorChar, "me", DateTimeOffset.UtcNow);

        Assert.Equal([_notes], ((IApprovedResearchFolders)Store()).List());
        Assert.Empty(((IApprovedResearchFolders)Store("another")).List());
        Assert.True(Store().Remove(_notes));
        Assert.False(Store().Remove(_notes));
        Assert.Empty(((IApprovedResearchFolders)Store()).List());
    }

    [Fact]
    public void Named_folders_ignore_urls_routes_and_paths_inside_the_repository()
    {
        var repo = Path.Combine(_root, "repo");
        var text = $"See https://example.com/home/x and /api/orders and {Path.Combine(repo, "src")} and ~/docs, then {_notes}.";

        var named = ResearchFolderPaths.Named(text, repo, Path.Combine(_root, "profile"));

        Assert.Contains(_notes, named);
        Assert.Contains(Path.Combine(_root, "profile", "docs"), named);
        Assert.Equal(2, named.Count);
    }

    private static string SourceFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Autopilot.Core")))
            {
                return Path.Combine(dir.FullName, "src");
            }
        }

        throw new DirectoryNotFoundException("The src folder was not found above the test binaries.");
    }
}
