using Autopilot.Core.Mcp;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Mcp;

/// <summary>The project's own .mcp.json (ADR 0280) fails closed: no code from a worktree and no silent use of the repository's server.</summary>
public sealed class LocalMcpFileTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public LocalMcpFileTests()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Project);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Repo => Path.Combine(_temp, "repo");

    private string Project => Path.Combine(_temp, "ws", "projects", "p");

    private void Local(string json) => File.WriteAllText(Path.Combine(Project, ".mcp.json"), json);

    private void Repository(string json) => File.WriteAllText(Path.Combine(Repo, ".mcp.json"), json);

    private static string Server(string command, params string[] args) =>
        $$"""{ "mcpServers": { "kb": { "command": "{{command}}", "args": [{{string.Join(", ", args.Select(a => $"\"{a}\""))}}] } } }""";

    private ProjectMcpAccess Resolve(params string[] names) =>
        ProjectMcpAccess.Resolve(names.ToDictionary(n => n, _ => (IReadOnlyList<string>)["get"]), Repo, Project);

    private string Record(ProjectMcpAccess access)
    {
        var folder = Path.Combine(_temp, "run", Guid.NewGuid().ToString("N")[..8]);
        access.Write(folder, "build");
        return File.ReadAllText(Path.Combine(folder, ProjectMcpAccess.FileName));
    }

    [Theory]
    [InlineData("node", "server.js")]
    [InlineData("node", "tools/server.js")]
    [InlineData("node", "server")]
    [InlineData("kb-server", "--config=cfg.json")]
    [InlineData("kb-server", "data/index")]
    [InlineData("bin/server", "-y")]
    public void A_relative_path_that_names_nothing_in_the_folder_of_the_file_leaves_the_server_out(string command, string arg)
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" } } }""");
        Local(Server(command, arg));

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.Equal(["kb"], access.Missing);
        Assert.Contains("problems", Record(access), StringComparison.Ordinal);
    }

    [Fact]
    public void What_names_a_file_or_folder_next_to_the_local_file_becomes_a_full_path()
    {
        Directory.CreateDirectory(Path.Combine(Project, "bin"));
        Directory.CreateDirectory(Path.Combine(Project, "data"));
        foreach (var name in new[] { "server.js", "cfg.json", Path.Combine("bin", "run") })
        {
            File.WriteAllText(Path.Combine(Project, name), string.Empty);
        }

        Local(Server("bin/run", "server.js", "data", "--config=cfg.json", "-y", "@scope/pkg", "https://example.org/x", "${KB_UNSET_REFERENCE}"));
        var kb = Resolve("kb").Servers["kb"];
        Assert.Equal(Path.Combine(Project, "bin", "run"), kb.Command);
        Assert.Equal([Path.Combine(Project, "server.js"), Path.Combine(Project, "data"), "--config=" + Path.Combine(Project, "cfg.json"),
            "-y", "@scope/pkg", "https://example.org/x", "${KB_UNSET_REFERENCE}"], kb.Args);

        Local(Server("node", "server"));
        Assert.Equal([Path.Combine(Project, "server.js")], Resolve("kb").Servers["kb"].Args);
    }

    [Fact]
    public void A_local_entry_with_a_cwd_is_left_out_because_Claude_Code_ignores_it()
    {
        Local("""{ "mcpServers": { "kb": { "command": "kb-server", "cwd": "work" } } }""");

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.Contains("cwd", Record(access), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "mcpServers": { "kb": { "command": "kb-server", "env": { "T": "secret-value" } }, }""")]
    [InlineData("""[ "secret-value" ]""")]
    [InlineData("""{ "mcpServer": {} }""")]
    [InlineData("""{ "mcpServers": [] }""")]
    public void A_broken_local_file_gives_no_listed_server_from_the_repository_and_says_why_without_values(string local)
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" }, "db": { "command": "repo-db" } } }""");
        Local(local);

        var access = Resolve("kb", "db");

        Assert.Empty(access.Servers);
        Assert.Empty(access.Tools);
        Assert.Equal(["kb", "db"], access.Missing);
        var record = Record(access);
        Assert.Contains(".mcp.json", record, StringComparison.Ordinal);
        Assert.Contains("problems", record, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", record, StringComparison.Ordinal);
    }

    [Fact]
    public void A_local_file_that_cannot_be_read_fails_closed()
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" } } }""");
        Directory.CreateDirectory(Path.Combine(Project, ".mcp.json"));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("""{ "url": "https://example.org/mcp", "type": "http" }""")]
    [InlineData("""{ "command": 5 }""")]
    [InlineData("""{ "command": "kb-server", "args": "one" }""")]
    [InlineData("""{ "command": "kb-server", "args": [1] }""")]
    [InlineData("""{ "command": "kb-server", "env": [] }""")]
    public void A_broken_entry_blocks_only_its_own_name(string entry)
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" }, "db": { "command": "repo-db" } } }""");
        Local($$"""{ "mcpServers": { "kb": {{entry}} } }""");

        var access = Resolve("kb", "db");

        Assert.Equal(["db"], access.Servers.Keys);
        Assert.Equal(["kb"], access.Missing);
    }

    [Theory]
    [InlineData("""{ "mcpServers": { "db": { "command": "local-db" } } }""", "local-db")]
    [InlineData("""{ broken""", null)]
    public async Task A_schedule_takes_the_server_it_records(string local, string? expected)
    {
        Repository("""{ "mcpServers": { "db": { "command": "repo-db" } } }""");
        Local(local);
        var store = new PromptScheduleStore(new Ws(Path.Combine(_temp, "ws")), "p");
        store.Add(new PromptSchedule("s", "S", "Say hello.", "daily", "23:59") { McpServers = ["db"] });
        var agent = new Recorder();
        IReadOnlyList<Autopilot.Core.Config.McpServerAccess> mcp = [new() { Server = "db", Tools = new Dictionary<string, IReadOnlyList<string>> { ["schedule"] = ["query"] } }];
        var runs = Path.Combine(_temp, "ws", "schedule-runs");

        await new ScheduledPromptRunner(store, agent, Repo, runs, [], projectMcp: mcp, dataFolder: Project).RunAsync(store.Get("s")!, false, default);

        var request = agent.Request!;
        Assert.Equal(expected, request.McpServers?["db"].Command);
        Assert.Equal(expected is not null, request.RoleConfig.AllowedTools.Contains("mcp__db"));
        var record = Assert.Single(Directory.GetFiles(runs, ProjectMcpAccess.FileName, SearchOption.AllDirectories));
        Assert.Contains(expected is null ? "problems" : "\"source\": \"project\"", File.ReadAllText(record), StringComparison.Ordinal);
        if (expected is null)
        {
            Assert.Contains("left out", File.ReadAllText(Assert.Single(Directory.GetFiles(runs, "run.log", SearchOption.AllDirectories))), StringComparison.Ordinal);
        }
    }

    private sealed class Recorder : IAgentRunner
    {
        public AgentRunRequest? Request { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new AgentRunResult(true, "Hello.", null, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, 0m));
        }
    }
}
