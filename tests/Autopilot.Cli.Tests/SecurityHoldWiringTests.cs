using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0307: the CLI's wiring of the hold, for a local task with a person's comment.</summary>
public sealed class SecurityHoldWiringTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class PassingFacts(params FileChange[] changes) : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput(changes, new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    [Fact]
    public async Task A_security_task_file_of_a_folder_without_a_workspace_is_not_held()
    {
        // Task files keep no comments, so there is nothing a person could have said there.
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        repo.Write(".autopilot/tasks/001-hello.md", "# Token check\nAdd hello.txt.\n");

        Assert.Null((await ImplementAsync(repo, null, "001")).NeedsPersonHold);
    }

    [Theory]
    [InlineData("ihor")]
    [InlineData("pool master")]
    [InlineData("research")]
    [InlineData("autopilot")]
    public async Task A_comment_alone_is_not_an_answer_of_a_person_so_the_security_task_is_not_run(string author)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var tasks = new LocalTaskService(new Workspace(_temp.Combine("ws")), "demo");
        var task = tasks.Add("Say hello", "Add hello.txt.", ["security"]);
        tasks.Comment(task.Number, "Only the greeting.", author);

        var result = await RunAsync(repo, tasks, task.Id);

        Assert.Equal(ImplementOutcome.NotReady, result.Outcome);
        Assert.Contains("no answer of a person was found", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_answer_of_a_person_on_a_local_security_task_lets_it_run_and_holds_its_change()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var tasks = new LocalTaskService(new Workspace(_temp.Combine("ws")), "demo");
        var task = tasks.Add("Say hello", "Add hello.txt.", ["security"]);
        // The first run records the question in the history; the answer is what 'task answer' records.
        Assert.Equal(ImplementOutcome.NotReady, (await RunAsync(repo, tasks, task.Id)).Outcome);
        TriageAnswer.Record(tasks, task.Number, "Only the greeting.", "ihor");

        var result = await ImplementAsync(repo, tasks, task.Id);

        Assert.NotNull(result.NeedsPersonHold);
    }

    [Theory]
    [InlineData("pool master", false)]
    [InlineData("research", false)]
    [InlineData("autopilot", false)]
    [InlineData("ihor", true)]
    public async Task On_a_task_about_security_by_its_words_only_the_comment_of_a_person_holds_the_change(string author, bool held)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var tasks = new LocalTaskService(new Workspace(_temp.Combine("ws")), "demo");
        var task = tasks.Add("Token check", "Add hello.txt.", []);
        tasks.Comment(task.Number, "Only the greeting.", author);

        var result = await ImplementAsync(repo, tasks, task.Id);

        Assert.Equal(held, result.NeedsPersonHold is not null);
    }

    [Theory]
    [InlineData("Import daily prices", null, false)]
    [InlineData("Import daily prices", "Also rotate the password.", true)]
    [InlineData("Token check", null, true)]
    public async Task An_answered_task_that_only_forbids_to_touch_tokens_is_held_by_its_title_or_an_answer_only(string title, string? secondAnswer, bool held)
    {
        // Issue 1170, with the history a real answer leaves on a local task.
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var tasks = new LocalTaskService(new Workspace(_temp.Combine("ws")), "demo");
        var task = tasks.Add(title, "Add hello.txt.\n\nDo not change anything about tokens or access.", []);
        tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Triage, "Triage: needs-human (low risk).", "Which prices?");
        TriageAnswer.Record(tasks, task.Number, "Closing prices.", "person");
        if (secondAnswer is not null)
        {
            // The history pairs only the first answer with the question.
            TriageAnswer.Record(tasks, task.Number, secondAnswer, "person");
        }

        var result = await ImplementAsync(repo, tasks, task.Id, new FileChange("hello.txt", FileChangeKind.Added, 1, 0));

        Assert.Equal(held, result.NeedsPersonHold is not null);
    }

    private static async Task<ImplementResult> ImplementAsync(TestRepo repo, LocalTaskService? tasks, string id, params FileChange[] changes)
    {
        var result = await RunAsync(repo, tasks, id, changes);

        Assert.True(result.Outcome == ImplementOutcome.Published, result.Message);
        return result;
    }

    private static async Task<ImplementResult> RunAsync(TestRepo repo, LocalTaskService? tasks, string id, params FileChange[] changes)
    {
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" }, WritablePaths = ["**"] }, repo.Root);
        var runner = new FakeAgentRunner((request, _) => request.Role switch
        {
            AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" }),
            AgentRole.Implementer => Write(request.WorkingDirectory),
            _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
        });
        var context = new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null)
        {
            DoctorChecksTools = false,
            RunnerFactory = () => runner,
            FactsCollectorFactory = _ => new PassingFacts(changes),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            WorktreeRoot = repo.WorktreeRoot,
        };
        var pipeline = await ProjectServices.CreatePipelineAsync(repo.Root, context, CancellationToken.None, tasks: tasks);
        await pipeline.TriageAsync(id, CancellationToken.None);

        return await pipeline.ImplementAsync(id, CancellationToken.None);

        static AgentRunResult Write(string folder)
        {
            File.WriteAllText(Path.Combine(folder, "hello.txt"), "hello\n");
            return FakeAgentRunner.Answer(new { summary = "Added hello.txt.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
        }
    }
}
