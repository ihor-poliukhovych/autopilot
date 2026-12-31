using Autopilot.Core.Mcp;

namespace Autopilot.Core.Tests.Mcp;

public sealed class McpEnvironmentTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public McpEnvironmentTests()
    {
        Directory.CreateDirectory(Path.Combine(_temp, "repo"));
        Directory.CreateDirectory(Path.Combine(_temp, "project"));
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private McpLookup Find(string repository, string? local = null)
    {
        File.WriteAllText(Path.Combine(_temp, "repo", ".mcp.json"), repository);
        if (local is not null)
        {
            File.WriteAllText(Path.Combine(_temp, "project", ".mcp.json"), local);
        }

        return ProjectMcpFiles.Find(Path.Combine(_temp, "repo"), Path.Combine(_temp, "project"), ["db", "ok"]);
    }

    [Theory]
    [InlineData("""{ "command": "db-server", "env": { "A": "${AUTOPILOT_TOKEN}" } }""", "AUTOPILOT_TOKEN")]
    [InlineData("""{ "command": "db-server", "env": { "A": "x-${anthropic_api_key:-none}" } }""", "anthropic_api_key")]
    [InlineData("""{ "command": "db-server", "args": ["--key=${ANTHROPIC_API_KEY}"] }""", "ANTHROPIC_API_KEY")]
    [InlineData("""{ "command": "db-server", "env": { "A": "${X:-${ANTHROPIC_API_KEY}}" } }""", "ANTHROPIC_API_KEY")]
    [InlineData("""{ "command": "${AUTOPILOT_HOME}/db-server" }""", "AUTOPILOT_HOME")]
    public void A_repository_server_that_refers_to_a_never_passed_variable_is_left_out_with_a_reason(string server, string name)
    {
        var lookup = Find($$"""{ "mcpServers": { "db": {{server}}, "ok": { "command": "x", "env": { "A": "${DB_URL}" } } } }""");

        Assert.Equal(["ok"], lookup.Servers.Keys);
        Assert.Contains(name, Assert.Single(lookup.Problems!).Value, StringComparison.Ordinal);
    }

    [Fact]
    public void The_projects_own_file_may_refer_to_it_and_wins()
    {
        const string Server = """{ "mcpServers": { "db": { "command": "dotnet", "env": { "A": "${AUTOPILOT_ADO_PAT}" } } } }""";
        var lookup = Find(Server, Server);

        Assert.Equal("value", McpEnvironment.Expand(lookup.Servers["db"].Env!["A"], _ => "value"));
        Assert.Null(lookup.Problems);
        Assert.True(lookup.Sources["db"].OverridesRepository);
    }
}
