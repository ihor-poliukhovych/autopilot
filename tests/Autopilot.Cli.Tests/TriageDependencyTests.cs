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

    [Theory]
    [InlineData("src/Data/Migrations/**", true)]
    [InlineData("src/Data/Migrations/**|!**/*Auth*.cs", true)]
    [InlineData("src/Core/**", false)]
    [InlineData("src/Core/**|!**/*Auth*.cs", false)]
    [InlineData("src/Core/**| !**/*Auth*.cs", false)]
    public async Task An_agent_ready_answer_that_writes_under_a_risk_path_becomes_needs_human_naming_the_path(string paths, bool needsHuman)
    {
        // ADR 0208: a person's answer ("the agent writes the migration") cannot make the task agent-ready, because the tool policy blocks the path.
        using var repo = await CreateRepoAsync("none", mergeDependency: false);
        var prompt = string.Empty;
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompt = request.Prompt;
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "The answer allows an additive migration.", acceptanceCriteria = new[] { "x" }, risk = "low", writePaths = paths.Split('|'), taskPaths = paths.Split('|') });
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
        if (!needsHuman)
        {
            Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
            return;
        }

        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Contains("Needs a person for src/Data/Migrations/**", result.Triage.Reason, StringComparison.Ordinal);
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

    private sealed class CutSource(CutComment cut) : IWorkItemSource
    {
        private readonly WorkItem _item = new("7", "Seven", "Do it.", []) { CutComments = [cut] };

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([_item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(_item);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task<(AutopilotPipeline Pipeline, StringWriter Log)> CutPipelineAsync(TestRepo repo, CutComment cut, object? answer = null)
    {
        var log = new StringWriter();
        var reply = answer ?? new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" };
        var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(reply));
        await Task.CompletedTask;
        return (new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig { BaseBranch = "main", WritablePaths = ["src/**"] },
            WorkItems = new CutSource(cut),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new NoFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            Log = log,
        }), log);
    }

    [Fact]
    public async Task A_cut_newest_comment_is_warned_about_and_makes_triage_needs_human_whatever_the_agent_said()
    {
        using var repo = await CreateRepoAsync("bug", mergeDependency: false);
        var (pipeline, log) = await CutPipelineAsync(repo, new CutComment("Ann", "2026-12-08", 1234, Newest: true),
            new { label = "needs-human", reason = "Which one?", acceptanceCriteria = new[] { "x" }, risk = "low", options = new[] { "A", "B" }, recommended = 1 });

        var result = Assert.Single(await pipeline.TriageAsync("7", CancellationToken.None));

        Assert.Null(result.Triage!.Options);
        Assert.Null(result.Triage.Recommended);
        Assert.Contains("Ann", log.ToString(), StringComparison.Ordinal);
        Assert.Contains("2026-12-08", log.ToString(), StringComparison.Ordinal);
        Assert.Contains("1234 characters", log.ToString(), StringComparison.Ordinal);
        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Contains("was cut", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("Split", result.Triage.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cut_older_comment_is_warned_about_but_triage_keeps_the_agents_verdict()
    {
        using var repo = await CreateRepoAsync("bug", mergeDependency: false);
        var (pipeline, log) = await CutPipelineAsync(repo, new CutComment("Bo", "2026-12-01", 50, Newest: false));

        var result = Assert.Single(await pipeline.TriageAsync("7", CancellationToken.None));

        Assert.Contains("50 characters", log.ToString(), StringComparison.Ordinal);
        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
    }

    [Fact]
    public async Task Implement_prints_the_same_cut_warning()
    {
        using var repo = await CreateRepoAsync("bug", mergeDependency: false);
        var cut = new CutComment("Ann", "2026-12-08", 1234, Newest: true);
        var (pipeline, log) = await CutPipelineAsync(repo, cut);

        await pipeline.ImplementAsync("7", CancellationToken.None);

        Assert.Contains(cut.Warning("7"), log.ToString(), StringComparison.Ordinal);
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
