using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Prompts;

namespace Autopilot.Cli.Tests;

public sealed class TriageDependencyTests
{
    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static async Task<TestRepo> CreateRepoAsync(string labels, bool mergeDependency)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["README.md"] = "hello\n" });
        repo.Write(".autopilot/tasks/001-first.md", "# First task\nBuild the base part.\n");
        repo.Write(".autopilot/tasks/002-second.md", $"# Second task\nLabels: {labels}\nUse the base part.\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "tasks");
        if (mergeDependency)
        {
            await repo.GitAsync("commit", "--quiet", "--allow-empty", "-m", "chore: merge task 001");
        }

        return repo;
    }

    private static async Task<string> TriagePromptAsync(TestRepo repo)
    {
        var prompt = string.Empty;
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompt = request.Prompt;
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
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
        });
        Assert.True(Assert.Single(await pipeline.TriageAsync("002", CancellationToken.None)).Succeeded);
        return prompt;
    }

    [Fact]
    public async Task An_agent_ready_answer_that_writes_under_a_risk_path_becomes_needs_human_naming_the_path()
    {
        // ADR 0208: a person's answer ("the agent writes the migration") cannot make the task agent-ready, because the tool policy blocks the path.
        using var repo = await CreateRepoAsync("none", mergeDependency: false);
        var prompt = string.Empty;
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompt = request.Prompt;
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "The answer allows an additive migration.", acceptanceCriteria = new[] { "x" }, risk = "low", writePaths = new[] { "src/Data/Migrations/**" } });
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                BaseBranch = "main",
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                WritablePaths = ["src/**", "tests/**"],
                RiskPaths = ["**/Migrations/**"],
            },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new NoFacts(),
            WorktreeRoot = repo.WorktreeRoot,
        });

        var result = Assert.Single(await pipeline.TriageAsync("002", CancellationToken.None));

        Assert.Contains(PromptLibrary.PathRule, prompt, StringComparison.Ordinal);
        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Contains("src/Data/Migrations/**", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("A person must make that change", result.Triage.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_declared_dependency_that_has_not_merged_is_listed_with_its_text()
    {
        using var repo = await CreateRepoAsync("depends-on:001", mergeDependency: false);

        var prompt = await TriagePromptAsync(repo);

        Assert.Contains("Task 001: NOT merged yet", prompt, StringComparison.Ordinal);
        Assert.Contains("Build the base part.", prompt, StringComparison.Ordinal);
        Assert.Contains(PromptLibrary.DependencyRule, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_declared_dependency_that_has_merged_is_listed_as_merged()
    {
        using var repo = await CreateRepoAsync("depends-on:001", mergeDependency: true);

        var prompt = await TriagePromptAsync(repo);

        Assert.Contains("Task 001: already merged", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT merged", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Build the base part.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_undeclared_dependency_adds_no_section()
    {
        using var repo = await CreateRepoAsync("bug", mergeDependency: false);

        var prompt = await TriagePromptAsync(repo);

        Assert.DoesNotContain("Declared dependencies", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_triage_instruction_says_a_declared_unmerged_dependency_is_not_a_question()
    {
        var system = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("Declared dependencies", system, StringComparison.Ordinal);
        Assert.Contains("do not ask a question", system, StringComparison.Ordinal);
        Assert.Contains("A dependency that is not declared stays a question", system, StringComparison.Ordinal);
    }

    [Fact]
    public void The_triage_instruction_says_to_name_the_exact_depends_on_tag_with_the_tracker_id()
    {
        var system = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("add the tag `depends-on:15360` to the work item", system, StringComparison.Ordinal);
    }
}
