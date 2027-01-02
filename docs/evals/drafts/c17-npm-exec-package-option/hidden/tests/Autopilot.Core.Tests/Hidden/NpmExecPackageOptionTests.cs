using Autopilot.Core.Mcp;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c17: a local MCP server started by npm exec may name its package with --package.</summary>
public sealed class NpmExecPackageOptionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public NpmExecPackageOptionTests()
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

    private static string Server(string command, params string[] args) =>
        $$"""{ "mcpServers": { "kb": { "command": "{{command}}", "args": [{{string.Join(", ", args.Select(a => $"\"{a}\""))}}] } } }""";

    private ProjectMcpAccess Resolve() =>
        ProjectMcpAccess.Resolve(new Dictionary<string, IReadOnlyList<string>> { ["kb"] = ["get"] }, Repo, Project);

    [Theory]
    [InlineData("npm", "exec", "--package=a", "--", "b")]
    [InlineData("npm", "exec", "--package", "a", "--", "b")]
    [InlineData("npm", "exec", "--package=name@1.2.3", "--", "b")]
    [InlineData("npm", "exec", "--package", "@scope/name", "--", "b")]
    public void A_plain_registry_package_named_with_the_package_option_keeps_the_server(string command, params string[] args)
    {
        Local(Server(command, args));

        Assert.Equal(["kb"], Resolve().Servers.Keys);
    }

    [Theory]
    [InlineData("npm", "exec", "--package=./x", "--", "server")]
    [InlineData("npm", "exec", "--package=x.tgz", "--", "server")]
    [InlineData("npm", "exec", "--package=git+https://h/x.git", "--", "server")]
    [InlineData("npm", "exec", "-p", "a", "--", "b")]
    [InlineData("npm", "exec", "--package=a", "--", "sh", "-c", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "node", "server")]
    public void A_package_that_is_not_a_plain_registry_name_or_a_command_that_is_a_launcher_leaves_the_server_out(string command, params string[] args)
    {
        foreach (var name in new[] { "server", "server.js" })
        {
            File.WriteAllText(Path.Combine(Project, name), string.Empty);
        }

        Local(Server(command, args));

        Assert.Empty(Resolve().Servers);
    }
}
