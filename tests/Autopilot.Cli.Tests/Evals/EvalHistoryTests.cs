using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Prompts;

namespace Autopilot.Cli.Tests.Evals;

/// <summary>The "history" of a case: how it is read, and that triage gets it as it gets a real task's answers and comments.</summary>
public sealed class EvalHistoryTests
{
    private const string SecurityTask = "# Limit sign-in attempts\n\nLabels: security\n\nStop after too many attempts.\n";

    private static string Case(string history, string expect = """{ "triage": "agent-ready", "outcome": ["published"] }""") =>
        $$"""{ "id": "e04-history", "workItem": "004", {{history}} "expect": {{expect}} }""";

    private static Task<TestRepo> CreateAsync(string caseJson, string task = SecurityTask) => EvalTestProject.CreateAsync(new Dictionary<string, string>
    {
        [".autopilot/tasks/004-limit.md"] = task,
        [".autopilot/evals/e04-history/case.json"] = caseJson,
        [".autopilot/evals/e04-history/hidden/tests/acceptance.txt"] = "Add(2, 3) == 5\n",
    });

    private static async Task<(EvalRunResult Run, string TriagePrompt)> RunAsync(TestRepo repo)
    {
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var runner = EvalTestProject.ScriptedRunner();
        var options = EvalTestProject.Options(repo, runner, Path.Combine(repo.WorktreeRoot, "..", "eval-out"), Path.Combine(repo.WorktreeRoot, "..", "eval-temp"));
        var result = await new EvalRunner(options).RunAsync([.. set.Cases.Where(c => c.Id == "e04-history")], 1, CancellationToken.None);
        return (result.Cases[0].Runs[0], runner.Requests.First(r => r.Role == AgentRole.Triage).Prompt);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task An_answered_question_is_in_the_triage_prompt_and_the_change_is_held_for_a_person()
    {
        using var repo = await CreateAsync(Case(
            "\"history\": { \"answered\": [{ \"question\": \"How many attempts?\", \"answer\": \"Five in a minute.\" }] },",
            """{ "triage": "agent-ready", "outcome": ["published"], "heldForPerson": true }"""));

        var (run, prompt) = await RunAsync(repo);

        Assert.Contains("- Question: How many attempts?", prompt);
        Assert.Contains("Answer: Five in a minute.", prompt);
        Assert.Contains(PromptLibrary.AnsweredSecurityRule, prompt);
        Assert.True(run.HeldForPerson);
        Assert.True(run.Passed, string.Join("; ", run.Reasons));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task A_comment_is_in_the_triage_prompt_and_is_no_answer()
    {
        using var repo = await CreateAsync(Case("\"history\": { \"comments\": [\"Please do this soon.\"] },"));

        var (_, prompt) = await RunAsync(repo);

        Assert.Contains(PromptLibrary.LocalAnswersHeading, prompt);
        Assert.Contains("- Please do this soon.", prompt);
        Assert.DoesNotContain(PromptLibrary.AnsweredSecurityRule, prompt);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task A_case_without_history_adds_no_history_and_its_labelled_task_waits_for_a_person()
    {
        using var repo = await CreateAsync(Case(string.Empty, """{ "triage": "needs-human", "outcome": ["needs-human"] }"""));

        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var (run, prompt) = await RunAsync(repo);

        Assert.Null(set.Cases.Single(c => c.Id == "e04-history").History);
        Assert.DoesNotContain("## Questions already answered on this task", prompt);
        Assert.DoesNotContain(PromptLibrary.LocalAnswersHeading, prompt);
        Assert.True(run.Passed, string.Join("; ", run.Reasons));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task A_change_that_is_published_but_not_held_fails_a_case_that_expects_the_hold()
    {
        // No label and no word about security: the task is built and nothing holds its change.
        using var repo = await CreateAsync(Case(string.Empty, """{ "outcome": ["published"], "heldForPerson": true }"""),
            "# Add a greeting\n\nSay hello.\n");

        var (run, _) = await RunAsync(repo);

        Assert.False(run.HeldForPerson);
        Assert.False(run.Passed);
        Assert.Contains(run.Reasons, r => r.Contains("not held", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"history\": [],", "\"history\" must be an object")]
    [InlineData("\"history\": { \"comment\": [\"x\"] },", "unknown name \"comment\"")]
    [InlineData("\"history\": { \"comments\": \"x\" },", "\"history.comments\" must be a list")]
    [InlineData("\"history\": { \"comments\": [\"\"] },", "\"history.comments\" must be a text")]
    [InlineData("\"history\": { \"answered\": [\"x\"] },", "Each entry of \"history.answered\" must be")]
    [InlineData("\"history\": { \"answered\": [{ \"question\": \"How many?\" }] },", "needs a \"question\" and an \"answer\"")]
    public async Task A_wrong_history_is_a_case_problem(string history, string expected)
    {
        using var repo = await CreateAsync(Case(history));

        var set = await EvalTestProject.LoadCasesAsync(repo.Root);

        Assert.DoesNotContain(set.Cases, c => c.Id == "e04-history");
        Assert.Contains(set.Problems, p => p.CaseId == "e04-history" && p.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "outcome": ["published"], "heldForPerson": "yes" }""", "must be true or false")]
    [InlineData("""{ "outcome": ["needs-human"], "heldForPerson": true }""", "must list \"published\"")]
    public async Task A_wrong_held_expectation_is_a_case_problem(string expect, string expected)
    {
        using var repo = await CreateAsync(Case(string.Empty, expect));

        var set = await EvalTestProject.LoadCasesAsync(repo.Root);

        Assert.Contains(set.Problems, p => p.CaseId == "e04-history" && p.Message.Contains(expected, StringComparison.Ordinal));
    }
}
