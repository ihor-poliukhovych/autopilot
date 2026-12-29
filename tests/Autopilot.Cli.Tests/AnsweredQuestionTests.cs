using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Tests;

/// <summary>D-069: a question a person answered is not asked again; triage gets the answer and applies it.</summary>
public sealed class AnsweredQuestionTests
{
    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static readonly object Ask = new
    {
        label = "needs-human",
        reason = "Close 448 as implemented and let a person take the screenshots?",
        options = new[] { "Close as implemented", "Keep it open" },
        recommended = 1,
        risk = "low",
    };

    private static readonly object Ready = new { label = "agent-ready", reason = "Clear after the answer.", acceptanceCriteria = new[] { "x" }, risk = "low" };

    private static TaskQuestion Answered(string question, string answer) =>
        new(question, DateTimeOffset.UtcNow.AddHours(-2), answer, DateTimeOffset.UtcNow.AddHours(-1));

    private static Task<(TriageItemResult Result, List<string> Prompts)> TriageAsync(IReadOnlyList<TaskQuestion> earlier, params object[] answers) =>
        TriageAsync(earlier, null, answers);

    private static Task<(TriageItemResult Result, List<string> Prompts)> TriageAsync(IReadOnlyList<TaskQuestion> earlier, IReadOnlyList<string>? localAnswers, params object[] answers) =>
        TriageAsync("# First task\nClose it.\n", earlier, localAnswers, answers);

    private static async Task<(TriageItemResult Result, List<string> Prompts)> TriageAsync(string taskFile, IReadOnlyList<TaskQuestion> earlier, IReadOnlyList<string>? localAnswers, params object[] answers)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["README.md"] = "hello\n" });
        repo.Write(".autopilot/tasks/001-first.md", taskFile);
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "tasks");
        var prompts = new List<string>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompts.Add(request.Prompt);
            return FakeAgentRunner.Answer(answers[Math.Min(prompts.Count, answers.Length) - 1]);
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                BaseBranch = "main",
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                WritablePaths = ["src/**", "tests/**"],
            },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new NoFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EarlierQuestions = _ => earlier,
            LocalAnswers = localAnswers is null ? null : _ => localAnswers,
        });
        var result = Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None));
        return (result, prompts);
    }

    [Fact]
    public async Task The_second_identical_question_is_applied_from_the_answer_and_not_asked()
    {
        var (result, prompts) = await TriageAsync(
            [Answered("Close 448 as implemented and let a person take the screenshots?", "Option A: Close as implemented")], Ask, Ready);

        Assert.True(result.Succeeded);
        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Option A: Close as implemented", prompts[0], StringComparison.Ordinal);
        Assert.Contains("This question was already answered", prompts[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_whose_option_is_the_chosen_option_counts_as_answered()
    {
        var (result, prompts) = await TriageAsync(
            [Answered("A differently worded question?", "Option B: Keep it open")], Ask, Ready);

        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        Assert.Equal(2, prompts.Count);
    }

    [Fact]
    public async Task A_new_question_is_asked_as_before()
    {
        var (result, prompts) = await TriageAsync(
            [Answered("Something else entirely?", "Option A: Yes")], Ask);

        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Single(prompts);
    }

    [Fact]
    public async Task When_triage_asks_the_same_question_again_it_stays_a_question_for_the_asked_again_card()
    {
        var (result, prompts) = await TriageAsync(
            [Answered("Close 448 as implemented and let a person take the screenshots?", "Option A: Close as implemented")], Ask, Ask);

        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Equal(2, prompts.Count);
    }

    [Fact]
    public async Task A_tracker_copy_with_a_local_answer_counts_it_and_flags_a_question_asked_again()
    {
        var earlier = new[] { Answered("Close 448 as implemented and let a person take the screenshots?", "Option A: Close as implemented\n\nKeep the name.") };
        IReadOnlyList<string> local = ["Answer to the triage question:\n\nOption A: Close as implemented\n\nKeep the name."];

        var (asked, prompts) = await TriageAsync(earlier, local, Ask, Ask);
        Assert.Equal(1, asked.LocalAnswerCount);
        Assert.True(asked.AskedAgain);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Keep the name.", prompts[0], StringComparison.Ordinal);

        var (ready, _) = await TriageAsync(earlier, local, Ask, Ready);
        Assert.False(ready.AskedAgain);
    }

    private static readonly object ClaimsAnAnswer = new
    {
        label = "agent-ready",
        reason = "A named person decided it (option 1), and this answer lifts the hold of ADR 0226.",
        acceptanceCriteria = new[] { "x" },
        risk = "low",
    };

    [Fact]
    public async Task A_security_task_without_an_answer_in_its_history_is_not_agent_ready_whatever_the_model_says()
    {
        var (result, _) = await TriageAsync("# Login\nLabels: security\nChange the login page.\n", [], null, ClaimsAnAnswer);

        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.StartsWith("Needs a person", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("no answer of a person was found", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("not an answer of a person", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Empty(result.Triage.AcceptanceCriteria);
    }

    [Fact]
    public async Task A_held_security_task_keeps_the_question_and_options_of_triage()
    {
        var (result, _) = await TriageAsync("# Login\nLabels: security\nChange the login page.\n", [], null, Ask);

        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Contains("no answer of a person was found", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("Close 448 as implemented", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("autopilot task answer", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Equal(["Close as implemented", "Keep it open"], result.Triage.Options);
        Assert.Equal(1, result.Triage.Recommended);
        // Triage asks the same again after the answer: it is still recognised as the question that was answered.
        Assert.NotNull(EarlierAnswers.Match("Close 448 as implemented and let a person take the screenshots?", null,
            [Answered(result.Triage.Reason, "Only the login page.")]));
    }

    [Fact]
    public async Task A_security_task_with_a_real_answer_is_agent_ready_and_other_tasks_are_not_changed()
    {
        const string security = "# Login\nLabels: security\nChange the login page.\n";
        var (byQuestion, _) = await TriageAsync(security, [Answered("Which page?", "Option A: the login page")], null, ClaimsAnAnswer);
        var (byLocal, _) = await TriageAsync(security, [], [TriageAnswer.CommentBody("Only the login page.")], ClaimsAnAnswer);
        // The text only mentions security and tokens; it has no label.
        var (unlabelled, _) = await TriageAsync("# Tokens\nRotate the security tokens in the docs.\n", [], null, ClaimsAnAnswer);

        Assert.Equal(TriageLabel.AgentReady, byQuestion.Triage!.Label);
        Assert.Equal(TriageLabel.AgentReady, byLocal.Triage!.Label);
        Assert.Equal(TriageLabel.AgentReady, unlabelled.Triage!.Label);
    }

    [Fact]
    public void Match_ignores_answers_older_than_the_window()
    {
        var old = new TaskQuestion("Close it?", DateTimeOffset.UtcNow.AddDays(-9), "Option A: Close", DateTimeOffset.UtcNow.AddDays(-8));

        Assert.NotNull(EarlierAnswers.Match("Close it?", null, [old]));
        // pause-allowed: a cut-off date as input, no time is measured
        Assert.Null(EarlierAnswers.Match("Close it?", null, [old], DateTimeOffset.UtcNow - EarlierAnswers.AskedAgainWindow));
    }
}
