using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.PromptBudgets;

[Trait("Category", "Convention")]
public sealed class TriageOptionActionRuleTests
{
    [Fact]
    public void The_triage_prompt_keeps_an_option_that_does_the_work_now_and_defers_a_part()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("An option that does work in this task and leaves one part to a person as a follow-up is `keep`", prompt);
        Assert.Contains("`close-and-follow-up` only for an option where this task does nothing more", prompt);
        Assert.Contains("name the deferred part alone", prompt);
    }
}
