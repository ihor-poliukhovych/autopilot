using System.Net;
using System.Text;
using Autopilot.Cli;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0261 through the program's own wiring: the intake while no pool runs, and the claim check of a run.</summary>
public sealed class HttpTaskSourceCliTests : IDisposable
{
    private const string Variable = "AUTOPILOT_TASKSOURCE_CLI_TEST";
    private readonly TempFolder _temp = new();
    private readonly FakeSource _source = new();
    private int _agentCalls;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private Workspace Workspace => new(_temp.Combine("ws"));

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            RunnerFactory = () => new FakeAgentRunner((_, _) =>
            {
                _agentCalls++;
                return FakeAgentRunner.Answer(new { label = "needs-human", reason = "Test." });
            }),
            Program = ("autopilot", []),
            TaskSourceClient = config => new HttpTaskSourceClient(new HttpClient(_source), config, _ => "test-token"),
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> ProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        var path = ConfigLoader.ConfigPath(repo.Root, Workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"intake\": { \"http\": { \"enabled\": true, \"url\": \"https://source.test/api\", \"project\": \"shop\", \"runner\": \"desk-1\", \"autoQueue\": \"off\", \"tokenEnvVar\": \"" + Variable + "\" } } }");
        return repo;
    }

    [Fact]
    public async Task The_scheduled_intake_takes_in_ready_tasks_while_no_pool_runs_and_says_how_long_the_claim_lasts()
    {
        using var repo = await ProjectAsync();
        new PromptScheduleStore(Workspace, "demo").Add(new PromptSchedule(ScheduleKinds.HttpIntakeId, "Task source intake", "x", ScheduleRepeats.Daily, "00:00")
        {
            Kind = ScheduleKinds.HttpIntake,
            EveryMinutes = 5,
        });

        var run = await RunAsync("schedule", "run", ScheduleKinds.HttpIntakeId, "--project", "demo");

        Assert.Equal(0, run.Exit);
        Assert.Contains("renewed only while a pool runs", run.Out, StringComparison.Ordinal);
        Assert.NotNull(new LocalTaskService(Workspace, "demo").FindByExternalId("tasksource:t-1"));
    }

    [Fact]
    public async Task Implement_starts_no_agent_for_a_task_another_runner_holds()
    {
        using var repo = await ProjectAsync();
        var tasks = new LocalTaskService(Workspace, "demo");
        var number = tasks.Import(new TaskImport("tasksource:t-1", "From the source", "> Add a file.", [], false, null, 1)).Task.Number;
        _source.Claim = HttpStatusCode.Conflict;

        var run = await RunAsync("implement", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--project", "demo");

        Assert.Equal(0, _agentCalls);
        Assert.Contains("claim on the task in the task source is lost", run.Out + run.Err, StringComparison.Ordinal);
        Assert.True(tasks.Get(number)!.Closed);
    }

    [Fact]
    public async Task A_claim_lost_while_the_agent_worked_publishes_nothing()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/Calc.cs"] = "public static class Calc { }\n", [".autopilot/tasks/001-add.md"] = "# Add numbers\nCalc.Add(a, b) should return a + b.\n" });
        var implemented = false;
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (request.Role == AgentRole.Triage)
            {
                return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
            }

            if (request.Role != AgentRole.Implementer)
            {
                return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }

            implemented = true;
            File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
            return FakeAgentRunner.Answer(new { summary = "Added Add.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig(),
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new Facts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            ConfirmClaim = (_, _) => Task.FromResult(!implemented),
        });

        await pipeline.TriageAsync("001", default);

        var result = await pipeline.ImplementAsync("001", default);

        Assert.True(implemented, result.Outcome + ": " + result.Message);
        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Contains("claim", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(repo.Root, "PULL_REQUEST.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_task_whose_claim_another_runner_holds_is_neither_merged_nor_published_as_a_draft()
    {
        using var repo = await ProjectAsync();
        var tasks = new LocalTaskService(Workspace, "demo");
        var task = tasks.Import(new TaskImport("tasksource:t-1", "From the source", "> Add a file.", [], false, null, 7)).Task;
        _source.Claim = HttpStatusCode.Conflict;
        HttpTaskSourceClient Client(HttpIntakeConfig config) => new(new HttpClient(_source), config, _ => "test-token");
        var config = new AutopilotConfig { Pool = new PoolConfig { Integration = new IntegrationConfig { Branch = "integration/night" } } };
        var integration = new IntegrationService(Workspace, "demo", repo.Git, config, repo.WorktreeRoot) { SourceClients = Client };
        await integration.EnsureBranchAsync(DateTimeOffset.UtcNow, default);

        var merged = await integration.MergeAsync("7", "autopilot/7", default);

        Assert.False(merged.Merged);
        Assert.True(tasks.Get(task.Number)!.Closed);

        // A draft left by a run of a second such task.
        var draft = tasks.Import(new TaskImport("tasksource:t-2", "Another one", "> Add a file.", [], false, null, 8)).Task;
        var folder = ProjectPaths.RunFolder(repo.Root, "8", null);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "PULL_REQUEST.md"), "# Another one\n");
        var runs = new RunStore(Workspace, "demo");
        runs.Record(new ImplementResult("8", ImplementOutcome.Published, "ok", "autopilot/8", folder, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        var calls = 0;
        var publishing = new DraftPublishing(repo.Root, null, new AutopilotConfig { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "github" } } },
            runs, Workspace, "demo", tasks, (_, _, _, _, _, _) =>
            {
                calls++;
                throw new InvalidOperationException("nothing may leave the machine");
            })
        { SourceClients = Client };

        var outcome = await publishing.PublishAsync(draft.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), default);

        Assert.Contains("claim in the task source", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    private sealed class Facts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private sealed class FakeSource : HttpMessageHandler
    {
        public HttpStatusCode Claim { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            var (status, body) = path switch
            {
                _ when path.EndsWith("/claim", StringComparison.Ordinal) => (Claim, "{}"),
                _ when path.Contains("state=ready", StringComparison.Ordinal) => (HttpStatusCode.OK, """[{"id":"t-1","number":1,"title":"From the source","body":"Add a file."}]"""),
                _ when path.Contains("state=claimed", StringComparison.Ordinal) => (HttpStatusCode.OK, "[]"),
                _ => (HttpStatusCode.OK, "{}"),
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
