using Autopilot.Core.Research;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot workspace research-folder</c> (ADR 0117): only a person at a terminal approves a folder.</summary>
public sealed class ResearchFolderCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-rfolder-" + Guid.NewGuid().ToString("N")[..8]);

    private TestRepo? _repo;

    public ResearchFolderCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "notes"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _repo?.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string Ws => Path.Combine(_root, "ws");

    private string Notes => Path.Combine(_root, "notes");

    private async Task<(int Exit, string Out)> RunAsync(string input, bool interactive, params string[] args)
    {
        var output = new StringWriter();
        var context = new CliContext(new StringReader(input), output, output) { DoctorChecksTools = false, IsInputInteractive = () => interactive };
        var exit = await CliApp.RunAsync([.. args, "--workspace", Ws], context);
        return (exit, output.ToString());
    }

    private async Task RegisterAsync()
    {
        _repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.txt"] = "a" });
        Assert.Equal(0, (await RunAsync(string.Empty, true, "project", "add", "p", "--repo", _repo.Root)).Exit);
    }

    [Fact]
    public async Task A_shell_without_a_terminal_cannot_approve_a_folder_even_when_it_pipes_a_yes()
    {
        await RegisterAsync();

        var (exit, text) = await RunAsync("yes\n", false, "workspace", "research-folder", "add", Notes, "--project", "p");

        Assert.NotEqual(0, exit);
        Assert.Contains("person at a terminal", text, StringComparison.Ordinal);
        Assert.Empty(new ResearchFolderApprovalStore(new Workspace(Ws), "p").Approvals());
    }

    [Fact]
    public async Task A_person_approves_with_a_typed_yes_lists_and_withdraws_the_folder()
    {
        await RegisterAsync();

        Assert.Equal(0, (await RunAsync("yes\n", true, "workspace", "research-folder", "add", Notes, "--project", "p")).Exit);
        var (_, listed) = await RunAsync(string.Empty, true, "workspace", "research-folder", "list", "--project", "p");
        Assert.Contains(Notes, listed, StringComparison.Ordinal);

        Assert.Equal(0, (await RunAsync(string.Empty, true, "workspace", "research-folder", "remove", Notes, "--project", "p")).Exit);
        var (_, after) = await RunAsync(string.Empty, true, "workspace", "research-folder", "list", "--project", "p");
        Assert.Contains("No folder is approved", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Any_answer_but_yes_approves_nothing()
    {
        await RegisterAsync();

        var (exit, text) = await RunAsync("no\n", true, "workspace", "research-folder", "add", Notes, "--project", "p");

        Assert.Equal(0, exit);
        Assert.Contains("Not approved", text, StringComparison.Ordinal);
        Assert.Empty(new ResearchFolderApprovalStore(new Workspace(Ws), "p").Approvals());
    }
}
