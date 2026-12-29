using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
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

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    [Theory]
    [InlineData("ihor", true)]
    [InlineData("pool master", false)]
    [InlineData("research", false)]
    [InlineData("autopilot", false)]
    public async Task A_comment_of_a_person_on_a_local_security_task_holds_its_change(string author, bool held)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" }, WritablePaths = ["**"] }, repo.Root);
        var tasks = new LocalTaskService(new Workspace(_temp.Combine("ws")), "demo");
        var task = tasks.Add("Say hello", "Add hello.txt.", ["security"]);
        tasks.Comment(task.Number, "Only the greeting.", author);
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
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            WorktreeRoot = repo.WorktreeRoot,
        };
        var id = task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var pipeline = await ProjectServices.CreatePipelineAsync(repo.Root, context, CancellationToken.None, tasks: tasks);
        await pipeline.TriageAsync(id, CancellationToken.None);

        var result = await pipeline.ImplementAsync(id, CancellationToken.None);

        Assert.True(result.Outcome == Autopilot.Core.Pipeline.ImplementOutcome.Published, result.Message);
        Assert.Equal(held, result.NeedsPersonHold is not null);

        static AgentRunResult Write(string folder)
        {
            File.WriteAllText(Path.Combine(folder, "hello.txt"), "hello\n");
            return FakeAgentRunner.Answer(new { summary = "Added hello.txt.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
        }
    }
}
