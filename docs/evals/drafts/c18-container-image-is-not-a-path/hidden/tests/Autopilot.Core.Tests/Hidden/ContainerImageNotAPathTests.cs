using Autopilot.Core.Mcp;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c18: the image after "docker run" is not a path of the project's own .mcp.json.</summary>
public sealed class ContainerImageNotAPathTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public ContainerImageNotAPathTests()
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
    [InlineData("docker", "run", "mcp/server")]
    [InlineData("podman", "run", "mcp/server")]
    [InlineData("/usr/bin/docker", "run", "-i", "--rm", "-e", "KEY=v", "mcp/server")]
    [InlineData("podman", "run", "-it", "--name=kb", "--env", "A=b", "ghcr.io/owner/repo:1.0")]
    [InlineData("docker", "run", "--", "owner/repo")]
    [InlineData("podman", "run", "localhost:5000/owner/repo")]
    public void An_image_after_docker_or_podman_run_is_passed_on_unchanged(string command, params string[] args)
    {
        Local(Server(command, args));

        var access = Resolve();

        Assert.Equal(args, access.Servers["kb"].Args);
    }

    [Theory]
    [InlineData("docker", "run", "-v", "./data:/data", "mcp/server")]
    [InlineData("docker", "run", "--env-file=./x.env", "mcp/server")]
    [InlineData("docker", "run", "mcp/server", "data/index")]
    [InlineData("docker", "run", "./image")]
    [InlineData("kb-server", "run", "mcp/server")]
    public void A_path_or_a_slash_value_other_than_the_image_is_still_judged(string command, params string[] args)
    {
        Local(Server(command, args));

        Assert.Empty(Resolve().Servers);
    }
}
