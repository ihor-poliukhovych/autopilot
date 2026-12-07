using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.PromptBudgets;

public sealed class ImplementerTimeoutRuleTests
{
    [Fact]
    public void The_implementer_prompt_forbids_repeating_a_test_command_that_hit_the_shell_limit()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Implementer);

        Assert.Contains("A test command that hit the 10-minute shell limit must not be run again unchanged", prompt);
        Assert.Contains("Run a filtered set instead (for example with `--filter`)", prompt);
    }
}
