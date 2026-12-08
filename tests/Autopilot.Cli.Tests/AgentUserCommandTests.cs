namespace Autopilot.Cli.Tests;

/// <summary>#886: <c>agent-user plan</c> prints the rules and changes nothing. Folders are temporary; no access list is touched.</summary>
public sealed class AgentUserCommandTests : IDisposable
{
    private const string Sid = "S-1-5-21-1-2-3-1001";

    private readonly TempFolder _temp = new();
    private TestRepo? _repo;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
        _repo?.Dispose();
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private static string Snapshot(string folder) =>
        string.Join("\n", Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));

    [Fact]
    public async Task Prints_one_line_per_rule_in_the_form_effect_right_path_and_changes_nothing()
    {
        _repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["README.md"] = "demo" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", _repo.Root)).Exit);
        var before = Snapshot(_temp.Combine("ws"));
        var worktrees = _temp.Combine("worktrees");
        var install = _temp.Combine("install");

        var result = await RunAsync("agent-user", "plan", "--sid", Sid, "--worktrees", worktrees, "--install", install, "--profile", _temp.Combine("profile"));

        Assert.Equal(0, result.Exit);
        var lines = result.Out.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, l => Assert.Matches(@"^(Allow|Deny) (Modify|ReadAndExecute|Read) \S", l));
        Assert.Contains($"Allow Modify {worktrees}", lines);
        Assert.Contains($"Allow ReadAndExecute {install}", lines);
        Assert.Contains(lines, l => l.StartsWith("Allow Modify ") && l.EndsWith(Path.Combine("projects", "demo", "out", "runs")));
        Assert.Contains(lines, l => l.StartsWith("Deny Read ") && l.EndsWith("autopilot.json"));
        Assert.Equal(before, Snapshot(_temp.Combine("ws")));
        Assert.False(Directory.Exists(worktrees));
        Assert.False(Directory.Exists(install));
    }

    [Fact]
    public async Task A_value_that_is_not_a_sid_is_a_usage_error_with_no_output()
    {
        var result = await RunAsync("agent-user", "plan", "--sid", "alice");

        Assert.NotEqual(0, result.Exit);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task The_sid_is_required()
    {
        var result = await RunAsync("agent-user", "plan");

        Assert.NotEqual(0, result.Exit);
        Assert.Equal(string.Empty, result.Out);
    }
}
