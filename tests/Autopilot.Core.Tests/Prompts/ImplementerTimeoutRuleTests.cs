using Autopilot.Core.Config;
using Autopilot.Core.Policy;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.PromptBudgets;

[Trait("Category", "Convention")]
public sealed class ImplementerTimeoutRuleTests
{
    [Fact]
    public void The_implementer_prompt_names_the_always_run_entries_as_dotnet_test_commands_only_when_they_are_set()
    {
        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);
        var entries = new[]
        {
            new AlwaysRunTest { Project = "tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj", Filter = "Category=Convention" },
            new AlwaysRunTest { Project = "tests/Other/Other.csproj" },
        };

        var set = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), alwaysRunTests: entries);
        var empty = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), alwaysRunTests: []);

        Assert.Contains("`dotnet test tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj --filter Category=Convention`", set, StringComparison.Ordinal);
        Assert.Contains("`dotnet test tests/Other/Other.csproj`", set, StringComparison.Ordinal);
        Assert.DoesNotContain("gate.alwaysRunTests", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("gate.alwaysRunTests", PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig()), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_always_run_command_is_allowed_by_the_policy_and_a_refused_term_is_left_out()
    {
        var entries = new[]
        {
            new AlwaysRunTest { Project = "tests/A/A.csproj", Filter = "FullyQualifiedName~X.Conventions|FullyQualifiedName~X.Docs" },
            new AlwaysRunTest { Project = "tests/B/B.csproj", Filter = "Name=a&Name=b|(Name=c)|Category=Fast" },
            new AlwaysRunTest { Project = "tests/with space/C.csproj" },
            new AlwaysRunTest { Project = "tests/D/D.csproj" },
        };
        var commands = new CommandsConfig { Test = "dotnet test Autopilot.slnx", FullTestsInGateOnly = true };

        var listing = AlwaysRunCommands.Build(entries, commands);

        Assert.Equal(
            [
                "dotnet test tests/A/A.csproj --filter FullyQualifiedName~X.Conventions",
                "dotnet test tests/A/A.csproj --filter FullyQualifiedName~X.Docs",
                "dotnet test tests/B/B.csproj --filter Category=Fast",
            ],
            listing.Commands);
        Assert.Equal(4, listing.LeftOut.Count);
        var policy = new ToolPolicy(AgentRole.Implementer, Path.GetTempPath(), ["Bash"], [], [], ["dotnet test"], 1, string.Empty, GateOnlyTestCommand: commands.Test);
        foreach (var command in listing.Commands)
        {
            var input = System.Text.Json.JsonSerializer.SerializeToElement(new { command });
            Assert.True(ToolPolicyEvaluator.Evaluate(new ToolCall("Bash", input), policy, 1).Allowed, command);
        }

        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);
        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], commands, alwaysRunTests: entries);
        Assert.Contains("The gate still runs them.", prompt, StringComparison.Ordinal);
        Assert.Equal("Name=a&Name=b|(Name=c)|Category=Fast", entries[1].Filter);
    }

    [Fact]
    public void The_implementer_prompt_forbids_repeating_a_test_command_that_hit_the_shell_limit()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Implementer);

        Assert.Contains("A test command that hit the 10-minute shell limit must not be run again unchanged", prompt);
        Assert.Contains("Run a filtered set instead (for example with `--filter`)", prompt);
    }
}
