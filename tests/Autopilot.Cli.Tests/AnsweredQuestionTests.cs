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
        TriageAsync(earlier, "Close it.\n", null, answers);

    private static async Task<(TriageItemResult Result, List<string> Prompts)> TriageAsync(IReadOnlyList<TaskQuestion> earlier, string body, List<IReadOnlyList<int>>? removed, params object[] answers)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["README.md"] = "hello\n" });
        repo.Write(".autopilot/tasks/001-first.md", "# First task\n" + body);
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
            RemoveAcceptanceTests = removed is null ? null : (_, numbers, _) =>
            {
                removed.Add(numbers);
                repo.Write(".autopilot/tasks/001-first.md", "# First task\n" + RemovedAcceptanceTests.Apply(body, numbers).Body);
                return Task.CompletedTask;
            },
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

    // ADR 0246: triage sees the tests numbered and, for an agent-ready result that names removed tests, code removes them from the list.
    [Fact]
    public async Task An_agent_ready_triage_that_names_removed_acceptance_tests_has_them_removed_from_the_list()
    {
        var body = AcceptanceTestsSection.Compose("Export the report.", ["Header row", "Second test", "Footer"]);
        var removed = new List<IReadOnlyList<int>>();
        var ready = new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "x" }, risk = "low", removedAcceptanceTests = new[] { 2, 7 } };

        var (result, prompts) = await TriageAsync([], body, removed, ready);

        Assert.True(result.Succeeded);
        Assert.Equal([2], Assert.Single(removed));
        Assert.Equal(["Header row", "Footer"], result.Triage!.AcceptanceTests);
        Assert.Contains("2. Second test", prompts[0], StringComparison.Ordinal);
        Assert.Contains("`removedAcceptanceTests`", prompts[0], StringComparison.Ordinal);

        var without = new List<IReadOnlyList<int>>();
        await TriageAsync([], body, without, new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "x" }, risk = "low" });
        Assert.Empty(without);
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
    public void Match_ignores_answers_older_than_the_window()
    {
        var old = new TaskQuestion("Close it?", DateTimeOffset.UtcNow.AddDays(-9), "Option A: Close", DateTimeOffset.UtcNow.AddDays(-8));

        Assert.NotNull(EarlierAnswers.Match("Close it?", null, [old]));
        // pause-allowed: a cut-off date as input, no time is measured
        Assert.Null(EarlierAnswers.Match("Close it?", null, [old], DateTimeOffset.UtcNow - EarlierAnswers.AskedAgainWindow));
    }
}
