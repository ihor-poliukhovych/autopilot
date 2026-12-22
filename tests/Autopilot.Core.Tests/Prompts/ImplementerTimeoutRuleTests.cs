using Autopilot.Core.Config;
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

        Assert.Contains("`dotnet test \"tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj\" --filter \"Category=Convention\"`", set, StringComparison.Ordinal);
        Assert.Contains("`dotnet test \"tests/Other/Other.csproj\"`", set, StringComparison.Ordinal);
        Assert.DoesNotContain("gate.alwaysRunTests", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("gate.alwaysRunTests", PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig()), StringComparison.Ordinal);
    }

    [Fact]
    public void The_implementer_prompt_forbids_repeating_a_test_command_that_hit_the_shell_limit()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Implementer);

        Assert.Contains("A test command that hit the 10-minute shell limit must not be run again unchanged", prompt);
        Assert.Contains("Run a filtered set instead (for example with `--filter`)", prompt);
    }
}
