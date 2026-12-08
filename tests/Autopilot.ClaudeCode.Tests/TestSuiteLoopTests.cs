using System.Text.Json;
using Autopilot.ClaudeCode.Hooks;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>ADR 0093: agents do not loop on a test suite longer than the shell limit.</summary>
public sealed class TestSuiteLoopTests : IDisposable
{
    private const string Suite = "dotnet test \"Autopilot.slnx\"";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private DateTimeOffset _now = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    public TestSuiteLoopTests() => Directory.CreateDirectory(Path.Combine(_dir, "wt"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ToolPolicy Policy(AgentRole role, string? gateOnly, string? guarded = null)
    {
        var request = new AgentRunRequest(
            role,
            Path.Combine(_dir, "wt"),
            "system",
            "prompt",
            new RolesConfig().For(role),
            ["src/**"],
            "{}",
            Path.Combine(_dir, "run"),
            ConfiguredCommands: ["dotnet build", Suite],
            GateOnlyTestCommand: gateOnly,
            GuardedTestCommand: guarded);
        var files = ClaudeRunFileWriter.Write(request, new ClaudeCodeRunnerOptions { HookCommand = "autopilot hook pre-tool-use" });
        return PolicyJson.Deserialize(File.ReadAllText(files.PolicyFile));
    }

    private static ToolCall Bash(string command) => new("Bash", JsonSerializer.SerializeToElement(new { command }));

    [Theory]
    [InlineData(AgentRole.Implementer)]
    [InlineData(AgentRole.Reviewer)]
    public void With_gate_only_tests_the_written_policy_denies_the_suite_and_allows_a_filtered_run(AgentRole role)
    {
        var policy = Policy(role, Suite);

        Assert.NotNull(policy.GateOnlyTestCommand);
        foreach (var whole in new[] { "dotnet test Autopilot.slnx", Suite, "dotnet test", Suite + " --no-build" })
        {
            var denied = ToolPolicyEvaluator.Evaluate(Bash(whole), policy, 1);
            Assert.False(denied.Allowed, whole);
            Assert.Contains("--filter", denied.Reason, StringComparison.Ordinal);
        }

        foreach (var filtered in new[]
        {
            "dotnet test --filter FullyQualifiedName~ReleaseRunTests",
            "dotnet test --filter=Name!~Slow",
            Suite + " --filter FullyQualifiedName~ReleaseRunTests",
        })
        {
            var allowed = ToolPolicyEvaluator.Evaluate(Bash(filtered), policy, 1);
            Assert.True(allowed.Allowed, $"{filtered}: {allowed.Reason}");
        }
    }

    [Theory]
    [InlineData("dotnet test --filter ~root")]
    [InlineData("dotnet test --filter=~root")]
    [InlineData("dotnet test --filter Name=x ~/other")]
    [InlineData("dotnet test --filter Name~x;ls")]
    [InlineData("git log --filter Name~x")]
    public void A_tilde_that_a_shell_could_expand_stays_denied(string command) =>
        Assert.False(ToolPolicyEvaluator.Evaluate(Bash(command), Policy(AgentRole.Implementer, Suite), 1).Allowed);

    [Fact]
    public void Without_the_setting_the_policy_is_as_before()
    {
        var policy = Policy(AgentRole.Implementer, null);

        Assert.Null(policy.GateOnlyTestCommand);
        Assert.True(ToolPolicyEvaluator.Evaluate(Bash(Suite), policy, 1).Allowed);
        Assert.True(ToolPolicyEvaluator.Evaluate(Bash("dotnet test Autopilot.slnx"), policy, 1).Allowed);
        Assert.False(ToolPolicyEvaluator.Evaluate(Bash("dotnet test --filter FullyQualifiedName~ReleaseRunTests"), policy, 1).Allowed);
    }

    private async Task<(int Exit, string Reason)> HookAsync(string command, TimeSpan took)
    {
        var input = JsonSerializer.Serialize(new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command } });
        var error = new StringWriter();
        var exit = await PreToolUseHook.RunAsync(
            Path.Combine(_dir, "run", ClaudeRunFiles.PolicyFileName), new StringReader(input), new StringWriter(), error,
            ToolPolicyEvaluator.Evaluate, ToolCallCounter.Increment,
            testRunCheck: (call, policy, allowed) => TestRunGuard.Check(call, policy, Path.Combine(_dir, "run", TestRunGuard.FileName), _now, allowed));
        _now += took;
        return (exit, error.ToString());
    }

    [Fact]
    public async Task The_fourth_unfiltered_run_after_three_slow_ones_is_denied_and_filtered_runs_are_not()
    {
        Policy(AgentRole.Implementer, null, Suite);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(PreToolUseHook.AllowExitCode, (await HookAsync(Suite, TimeSpan.FromMinutes(10))).Exit);
        }

        var fourth = await HookAsync("dotnet test Autopilot.slnx", TimeSpan.FromSeconds(5));

        Assert.Equal(PreToolUseHook.DenyExitCode, fourth.Exit);
        Assert.Contains("--filter", fourth.Reason, StringComparison.Ordinal);
        Assert.Equal(PreToolUseHook.AllowExitCode, (await HookAsync("dotnet test --filter FullyQualifiedName=A.B.C", TimeSpan.FromMinutes(10))).Exit);
        Assert.Equal(PreToolUseHook.AllowExitCode, (await HookAsync("dotnet test --filter ReleaseRunTests", TimeSpan.FromMinutes(10))).Exit);
        Assert.Equal(PreToolUseHook.AllowExitCode, (await HookAsync("dotnet build", TimeSpan.FromSeconds(5))).Exit);
        Assert.Equal(PreToolUseHook.DenyExitCode, (await HookAsync(Suite, TimeSpan.FromSeconds(5))).Exit);
    }

    [Fact]
    public async Task Quick_runs_and_slow_filtered_runs_do_not_count()
    {
        Policy(AgentRole.Implementer, null, Suite);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(PreToolUseHook.AllowExitCode, (await HookAsync(Suite, TimeSpan.FromMinutes(3))).Exit);
            Assert.Equal(PreToolUseHook.AllowExitCode, (await HookAsync("dotnet test --filter Name=x", TimeSpan.FromMinutes(10))).Exit);
        }
    }

    [Fact]
    public void With_gate_only_tests_a_filtered_run_is_progress_for_the_stall_check()
    {
        var filtered = Bash("dotnet test tests/App.Tests --filter ReleaseRunTests");

        Assert.True(StallTracker.IsProjectCheck(filtered, Policy(AgentRole.Implementer, Suite)));
        Assert.False(StallTracker.IsProjectCheck(filtered, Policy(AgentRole.Implementer, null)));
    }

    [Fact]
    public void An_agent_run_has_background_tasks_off()
    {
        var environment = new Dictionary<string, string?>();

        ClaudeEnvironment.ApplyForRun(environment);

        Assert.Equal("1", environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"]);
    }
}
