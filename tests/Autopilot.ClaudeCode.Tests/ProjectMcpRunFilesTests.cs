using Autopilot.Core.Scheduling;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>What a run's files say about the project's MCP servers and the files the policy guards (ADR 0280).</summary>
public sealed class ProjectMcpRunFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public ProjectMcpRunFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_cwd_of_the_repository_file_is_not_written_to_the_run_config()
    {
        File.WriteAllText(Path.Combine(_dir, ".mcp.json"), """{ "mcpServers": { "kb": { "command": "kb-server", "cwd": "somewhere" } } }""");

        var config = ClaudeRunFileWriter.BuildMcpConfigJson(ScheduledPromptRunner.McpServersOf(_dir, ["kb"]));

        Assert.Contains("kb-server", config, StringComparison.Ordinal);
        Assert.DoesNotContain("somewhere", config, StringComparison.Ordinal);
    }

    [Fact]
    public void The_policy_carries_the_projects_folder_of_the_workspace_in_use_and_the_folders_of_run_configs()
    {
        var workspace = Path.Combine(_dir, "elsewhere");
        var outFolder = Path.Combine(workspace, "projects", "p", "out");

        var policy = ClaudeRunFileWriter.BuildPolicy(TestData.Request() with { RunConfigFolders = [outFolder] }, ClaudeRunFiles.For(_dir), workspace);
        var read = PolicyJson.Deserialize(PolicyJson.Serialize(policy));

        Assert.Equal(Path.Combine(workspace, "projects"), read.WorkspaceProjectsFolder);
        Assert.Equal([outFolder], read.RunConfigFolders);
    }
}
