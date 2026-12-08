using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Policy;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Git;

/// <summary>The related projects of a project: the read-only copy at the base branch, its prompt section, and what the tool policy lets a run do there.</summary>
public sealed class RelatedRepositoriesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-related-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Workspace.Workspace _workspace;

    public RelatedRepositoriesTests()
    {
        Directory.CreateDirectory(_root);
        _workspace = new Workspace.Workspace(Path.Combine(_root, "ws"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private static async Task<string> GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    private async Task<string> BackendAsync()
    {
        var repo = Path.Combine(_root, "backend");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "--local", "user.name", "t");
        await GitAsync(repo, "config", "--local", "user.email", "t@example.com");
        await GitAsync(repo, "config", "--local", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "src", "Dto.cs"), "public record OrderDto(int Id);\n");
        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "Backend rules.\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "first");
        new ProjectRegistry(_workspace).Add(new NewProject("backend", repo));
        return repo;
    }

    private static IReadOnlyList<RelatedProjectConfig> Related(params string[] keys) =>
        [.. keys.Select(k => new RelatedProjectConfig { Project = k, Why = "its API contracts" })];

    [Fact]
    public async Task The_copy_is_a_detached_worktree_at_the_base_branch_head_and_moves_when_the_base_moves()
    {
        var repo = await BackendAsync();

        var first = Assert.Single(await RelatedRepositories.PrepareAsync(_workspace, "web", Related("backend"), null, default));

        Assert.Equal(RelatedRepositories.FolderOf(_workspace, "web", "backend"), first.Folder);
        Assert.Equal("its API contracts", first.Why);
        Assert.Contains("OrderDto(int Id);", File.ReadAllText(Path.Combine(first.Folder, "src", "Dto.cs")));
        Assert.Equal("HEAD", await GitAsync(first.Folder, "rev-parse", "--abbrev-ref", "HEAD"));

        File.WriteAllText(Path.Combine(repo, "src", "Dto.cs"), "public record OrderDto(int Id, string Name);\n");
        await GitAsync(repo, "commit", "-q", "-am", "second");

        var second = Assert.Single(await RelatedRepositories.PrepareAsync(_workspace, "web", Related("backend"), null, default));

        Assert.Equal(first.Folder, second.Folder);
        Assert.Contains("string Name", File.ReadAllText(Path.Combine(second.Folder, "src", "Dto.cs")));
        // The person's own working copy keeps its checked-out branch.
        Assert.Equal("main", await GitAsync(repo, "rev-parse", "--abbrev-ref", "HEAD"));
    }

    [Fact]
    public async Task A_related_project_that_is_not_registered_is_skipped_with_a_warning()
    {
        await BackendAsync();
        var warnings = new List<string>();

        var prepared = await RelatedRepositories.PrepareAsync(_workspace, "web", Related("backend", "ghost"), warnings.Add, default);

        Assert.Equal(["backend"], prepared.Select(r => r.Project));
        Assert.Contains(warnings, w => w.Contains("ghost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_reads_the_related_folder_and_is_denied_a_write_or_a_command_there()
    {
        await BackendAsync();
        var related = Assert.Single(await RelatedRepositories.PrepareAsync(_workspace, "web", Related("backend"), null, default));
        var worktree = Path.Combine(_root, "wt");
        Directory.CreateDirectory(worktree);
        var policy = new ToolPolicy(AgentRole.Implementer, worktree, ["Read", "Grep", "Glob", "Write", "Edit", "Bash"], ["**"], [], ["git status"], 100,
            Path.Combine(_root, "counter"), ReadOnlyFolders: [related.Folder]);

        bool Allowed(string tool, object input) =>
            ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), policy, 1).Allowed;

        var dto = Path.Combine(related.Folder, "src", "Dto.cs");
        Assert.True(Allowed("Read", new { file_path = dto }));
        Assert.True(Allowed("Read", new { file_path = Path.Combine(related.Folder, "AGENTS.md") }));
        Assert.True(Allowed("Grep", new { pattern = "OrderDto", path = related.Folder }));
        Assert.True(Allowed("Glob", new { pattern = "src/*.cs", path = related.Folder }));
        Assert.False(Allowed("Write", new { file_path = dto, content = "x" }));
        Assert.False(Allowed("Edit", new { file_path = dto, old_string = "a", new_string = "b" }));
        Assert.False(Allowed("Bash", new { command = $"rm {dto}" }));
        Assert.False(Allowed("Bash", new { command = $"cat {dto} > {dto}" }));
        Assert.False(Allowed("Read", new { file_path = Path.Combine(_root, "backend", "src", "Dto.cs") }));
    }

    [Fact]
    public void The_prompt_section_lists_each_project_with_its_why_and_folder_and_is_empty_without_any()
    {
        var section = RelatedRepositories.Section([
            new RelatedRepository("backend", "its API contracts", @"C:\ws\related\backend"),
            new RelatedRepository("shared", string.Empty, @"C:\ws\related\shared")]);

        Assert.Contains("## Related repositories", section);
        Assert.Contains(@"- backend (its API contracts): C:\ws\related\backend", section);
        Assert.Contains(@"- shared: C:\ws\related\shared", section);
        Assert.Contains("read-only", section);
        Assert.Contains("AGENTS.md or CLAUDE.md first", section);
        Assert.Equal(string.Empty, RelatedRepositories.Section([]));
    }

    [Fact]
    public void The_config_rejects_an_unknown_key_the_project_itself_a_duplicate_and_an_empty_key()
    {
        var known = (IReadOnlyCollection<string>)["web", "backend"];

        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { Related = Related("backend") }, "web", known));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Related = Related("ghost") }, "web", known), p => p.Contains("\"ghost\"") && p.Contains("not a project"));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Related = Related("web") }, "web", known), p => p.Contains("the project itself"));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Related = Related("backend", "backend") }, "web", known), p => p.Contains("more than once"));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Related = Related("") }, "web", known), p => p.Contains("without a"));
        // Without the workspace only the shape is checked.
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { Related = Related("anything") }));
    }

    [Fact]
    public void The_related_list_is_read_from_the_json_and_is_empty_by_default()
    {
        var config = ConfigLoader.Parse("""{ "related": [ { "project": "backend", "why": "its API" } ] }""");

        var entry = Assert.Single(config.Related);
        Assert.Equal("backend", entry.Project);
        Assert.Equal("its API", entry.Why);
        Assert.Empty(ConfigLoader.Parse("{}").Related);
    }
}
