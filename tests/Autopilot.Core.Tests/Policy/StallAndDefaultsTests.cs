using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

/// <summary>Task 637: the stall check, the hard ceiling, read-only git and the role defaults.</summary>
public sealed class StallAndDefaultsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "autopilot-stall-tests", Guid.NewGuid().ToString("N")[..10]);

    public StallAndDefaultsTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private ToolPolicy Policy(int stall = 3, int ceiling = 300, IReadOnlyList<string>? configured = null) => new(
        AgentRole.Implementer, _folder, ["Read", "Bash", "Edit"], ["src/**"], [], ["git status"], ceiling, Path.Combine(_folder, "tool-calls.count"),
        configured, null, stall);

    private static ToolCall Call(string tool, object input) => new(tool, JsonSerializer.SerializeToElement(input));

    private string StateFile => Path.Combine(_folder, StallTracker.FileName);

    [Fact]
    public void A_run_that_makes_calls_in_a_row_with_no_change_stops_and_the_message_says_it_is_a_stall()
    {
        var policy = Policy(stall: 3);
        string? Check() => StallTracker.Check(Call("Read", new { file_path = "a" }), policy, StateFile, _ => "same");

        Assert.Null(Check()); // the first call starts the count
        Assert.Null(Check()); // 1 without a change
        Assert.Null(Check()); // 2
        var stalled = Check(); // 3 in a row

        Assert.NotNull(stalled);
        Assert.Contains("stall check", stalled, StringComparison.Ordinal);
        Assert.Contains("3 tool calls in a row", stalled, StringComparison.Ordinal);
        Assert.DoesNotContain("hard ceiling", stalled, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("Write")]
    [InlineData("MultiEdit")]
    [InlineData("NotebookEdit")]
    public void A_file_write_is_never_denied_by_the_stall_check_and_a_change_lets_the_next_call_through(string tool)
    {
        var policy = Policy(stall: 2);
        var signature = "a";
        string? Read() => StallTracker.Check(Call("Read", new { file_path = "a" }), policy, StateFile, _ => signature);
        Read();
        Read();
        Assert.NotNull(Read()); // stalled

        Assert.Null(StallTracker.Check(Call(tool, new { file_path = "a" }), policy, StateFile, _ => signature));
        signature = "b"; // the write changed the worktree
        Assert.Null(Read());
    }

    [Fact]
    public void A_changed_file_resets_the_count()
    {
        var policy = Policy(stall: 3);
        var signature = "a";
        string? Check() => StallTracker.Check(Call("Read", new { file_path = "a" }), policy, StateFile, _ => signature);

        Check();
        Check();
        Check();
        signature = "b"; // a file changed
        Assert.Null(Check());
        Assert.Null(Check());
        Assert.Null(Check());
        Assert.NotNull(Check());
    }

    [Fact]
    public void A_build_or_test_run_counts_as_progress_but_another_shell_command_does_not()
    {
        var policy = Policy(stall: 2, configured: ["dotnet test"]);
        string? Run(string command) => StallTracker.Check(Call("Bash", new { command }), policy, StateFile, _ => "same");

        Run("git status");
        Assert.Null(Run("git status"));
        Assert.Null(Run("dotnet test --no-build")); // a new test result: the count starts over
        Assert.Null(Run("git status"));
        Assert.NotNull(Run("git status"));
    }

    [Fact]
    public void The_final_structured_answer_is_never_counted_or_stopped_and_a_role_without_a_stall_check_is_never_stopped()
    {
        var policy = Policy(stall: 1);
        StallTracker.Check(Call("Read", new { file_path = "a" }), policy, StateFile, _ => "same");
        StallTracker.Check(Call("Read", new { file_path = "a" }), policy, StateFile, _ => "same");

        Assert.Null(StallTracker.Check(Call("StructuredOutput", new { x = 1 }), policy, StateFile, _ => "same"));
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(StallTracker.Check(Call("Read", new { file_path = "a" }), Policy(stall: 0), Path.Combine(_folder, "other.state"), _ => "same"));
        }
    }

    [Fact]
    public void A_worktree_that_cannot_be_read_counts_as_progress()
    {
        var policy = Policy(stall: 2);
        for (var i = 0; i < 6; i++)
        {
            Assert.Null(StallTracker.Check(Call("Read", new { file_path = "a" }), policy, StateFile, _ => null));
        }
    }

    [Fact]
    public void The_hard_ceiling_is_a_separate_message_from_the_stall()
    {
        var decision = ToolPolicyEvaluator.Evaluate(Call("Read", new { file_path = "src/a.cs" }), Policy(ceiling: 300), 301);

        Assert.False(decision.Allowed);
        Assert.Contains("hard ceiling of 300 tool calls", decision.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("stall", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("git log", true)]
    [InlineData("git log --oneline -5", true)]
    [InlineData("git show HEAD", true)]
    [InlineData("git diff", true)]
    [InlineData("git status", true)]
    [InlineData("git rev-parse HEAD", true)]
    [InlineData("git ls-files", true)]
    [InlineData("git branch", true)]
    [InlineData("git branch -a", true)]
    [InlineData("git branch --list feat*", true)]
    [InlineData("git branch --show-current", true)]
    [InlineData("git branch -D main", false)]
    [InlineData("git branch -d main", false)]
    [InlineData("git branch -m old new", false)]
    [InlineData("git branch newname", false)]
    [InlineData("git branch --delete main", false)]
    [InlineData("git branch -f main HEAD", false)]
    [InlineData("git push", false)]
    [InlineData("git checkout main", false)]
    [InlineData("git log --output=x.txt", false)]
    public void Read_only_git_is_allowed_and_anything_that_changes_a_branch_or_the_history_is_not(string command, bool allowed)
    {
        var policy = Policy() with { AllowedCommands = [.. ToolPolicyEvaluator.ReadOnlyGitCommands] };

        Assert.Equal(allowed, ToolPolicyEvaluator.Evaluate(Call("Bash", new { command }), policy, 1).Allowed);
    }

    [Fact]
    public void Role_defaults_are_a_high_ceiling_a_stall_check_and_a_timeout_per_role()
    {
        Assert.Equal(300, RoleConfig.ImplementerDefault.MaxToolCalls);
        Assert.Equal(40, RoleConfig.DefaultStallCalls);
        Assert.Equal(TimeSpan.FromMinutes(60), RoleConfig.ImplementerDefault.TimeoutFor(AgentRole.Implementer));
        Assert.Equal(TimeSpan.FromMinutes(30), RoleConfig.ReviewerDefault.TimeoutFor(AgentRole.Reviewer));
        Assert.Equal(TimeSpan.FromMinutes(90), (RoleConfig.ImplementerDefault with { TimeoutMinutes = 90 }).TimeoutFor(AgentRole.Implementer));
        Assert.True(RoleConfig.ImplementerDefault.CanChangeFiles);
        Assert.False(RoleConfig.ReviewerDefault.CanChangeFiles);
        Assert.Contains("git show", RoleConfig.ReviewerDefault.AllowedCommands);
        Assert.Contains("dotnet build", RoleConfig.ReviewerDefault.AllowedCommands);
    }
}
