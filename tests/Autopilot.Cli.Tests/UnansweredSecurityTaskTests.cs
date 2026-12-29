using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0312: a task with the label security gets no agent work until its history holds a person's answer.</summary>
public sealed class UnansweredSecurityTaskTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly List<AgentRunRequest> _requests = [];
    private object _triage = Ready;

    private static readonly object Ready = new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" };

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

    private static Task<TestRepo> RepoAsync() => TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });

    private LocalTaskService Tasks() => new(new Workspace(_temp.Combine("ws")), "demo");

    private Task<AutopilotPipeline> PipelineAsync(TestRepo repo, LocalTaskService? tasks, Func<AutopilotPipelineOptions, AutopilotPipelineOptions>? adjust = null)
    {
        ConfigLoader.Save(new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" },
            WritablePaths = ["**"],
            Investigate = new InvestigateConfig { Enabled = true },
        }, repo.Root);
        var runner = new FakeAgentRunner((request, _) =>
        {
            _requests.Add(request);
            return request.Role switch
            {
                AgentRole.Triage => FakeAgentRunner.Answer(_triage),
                AgentRole.Investigate => FakeAgentRunner.Answer(Report),
                AgentRole.Implementer => Write(request.WorkingDirectory),
                _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            };
        });
        var context = new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null)
        {
            DoctorChecksTools = false,
            RunnerFactory = () => runner,
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            WorktreeRoot = repo.WorktreeRoot,
        };
        return ProjectServices.CreatePipelineAsync(repo.Root, context, CancellationToken.None, tasks: tasks, adjustOptions: adjust);

        static AgentRunResult Write(string folder)
        {
            File.WriteAllText(Path.Combine(folder, "hello.txt"), "hello\n");
            return FakeAgentRunner.Answer(new { summary = "Added hello.txt.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
        }
    }

    private static readonly object Report = new
    {
        answer = "Yes.",
        evidence = new[] { "README.md:1" },
        scope = "One file",
        solutionOptions = new[] { "Add it" },
        draftReply = "Done.",
        outcome = "agent-ready",
        question = "Add it?",
        decisionOptions = new[] { "Yes", "No" },
        recommended = 1,
        closeReason = "Nothing to change.",
        brief = "Add hello.txt.",
        acceptanceCriteria = new[] { "hello.txt exists" },
        writePaths = new[] { "hello.txt" },
        risk = "low",
        unavailable = Array.Empty<string>(),
    };

    private PipelinePoolTasks PoolTasks(TestRepo repo, LocalTaskService tasks, AutopilotPipeline pipeline)
    {
        var triage = new TriageStore(repo.Root);
        return new PipelinePoolTasks(pipeline, new LocalTaskWorkItemSource(tasks, triage), triage, tasks, new GitClient(repo.Root), new AutopilotConfig(), null);
    }

    private bool Implemented() => _requests.Any(r => r.Role == AgentRole.Implementer);

    [Fact]
    public async Task An_agent_ready_outcome_of_an_investigation_is_held_too()
    {
        using var repo = await RepoAsync();
        var tasks = Tasks();
        var task = tasks.Add("Say hello?", "Do we need hello.txt?", ["security"]);
        _triage = new { label = "needs-human", kind = "investigate", reason = "Do we need it?", acceptanceCriteria = Array.Empty<string>(), risk = "low" };
        var pipeline = await PipelineAsync(repo, tasks);

        var result = Assert.Single(await pipeline.TriageAsync(task.Id, CancellationToken.None));

        Assert.Contains(_requests, r => r.Role == AgentRole.Investigate);
        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Contains("no answer of a person was found", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Equal(TriageLabel.NeedsHuman, (await new TriageStore(repo.Root).LoadAsync(task.Id, CancellationToken.None))!.Label);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stored_agent_ready_verdict_does_not_let_a_task_in_whose_label_came_later(bool throughThePool)
    {
        using var repo = await RepoAsync();
        var tasks = Tasks();
        var task = tasks.Add("Say hello", "Add hello.txt.", []);
        var pipeline = await PipelineAsync(repo, tasks);
        await pipeline.TriageAsync(task.Id, CancellationToken.None);
        tasks.ChangeLabels(task.Number, ["security"], null);

        if (throughThePool)
        {
            var state = await PoolTasks(repo, tasks, pipeline).TriageStateAsync(task.Id, CancellationToken.None);
            Assert.Equal(PoolTriageState.NeedsHuman, state.State);
        }
        else
        {
            Assert.Equal(ImplementOutcome.NotReady, (await pipeline.ImplementAsync(task.Id, CancellationToken.None)).Outcome);
        }

        Assert.False(Implemented());
        // The hold put the question in the history, so one answer is enough.
        TriageAnswer.Record(tasks, task.Number, "Only the greeting.", "ihor");
        await pipeline.TriageAsync(task.Id, CancellationToken.None);
        Assert.Equal(ImplementOutcome.Published, (await pipeline.ImplementAsync(task.Id, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task The_pool_gives_a_labelled_task_nobody_answered_to_no_research_agent()
    {
        using var repo = await RepoAsync();
        var tasks = Tasks();
        var task = tasks.Add("Compare logins", "Read about logins.", ["research", "security"]);
        var pool = PoolTasks(repo, tasks, await PipelineAsync(repo, tasks));

        Assert.Contains("task answer", await pool.SecurityHoldAsync(task.Id, CancellationToken.None), StringComparison.Ordinal);
        TriageAnswer.Record(tasks, task.Number, "Only the docs.", "ihor");
        Assert.Null(await pool.SecurityHoldAsync(task.Id, CancellationToken.None));
    }

    [Fact]
    public async Task A_history_that_cannot_be_read_holds_the_task_and_keeps_the_stored_verdict()
    {
        using var repo = await RepoAsync();
        var tasks = Tasks();
        var task = tasks.Add("Say hello", "Add hello.txt.", []);
        var pipeline = await PipelineAsync(repo, tasks, o => o with { EarlierQuestions = _ => throw new IOException("locked") });
        await pipeline.TriageAsync(task.Id, CancellationToken.None);
        tasks.ChangeLabels(task.Number, ["security"], null);

        var result = await pipeline.ImplementAsync(task.Id, CancellationToken.None);

        Assert.Equal(ImplementOutcome.NotReady, result.Outcome);
        Assert.Contains("could not be read", result.Message, StringComparison.Ordinal);
        Assert.Equal(TriageLabel.AgentReady, (await new TriageStore(repo.Root).LoadAsync(task.Id, CancellationToken.None))!.Label);
    }

    [Fact]
    public async Task A_conflict_of_a_published_branch_is_not_given_to_an_agent_for_an_unanswered_task()
    {
        using var repo = await RepoAsync();
        var tasks = Tasks();
        var task = tasks.Add("Say hello", "Add hello.txt.", ["security"]);
        var pipeline = await PipelineAsync(repo, tasks);

        var resolved = await pipeline.ResolvePublishedConflictsAsync(LocalTaskWorkItemSource.ToItem(task), repo.Root, ["hello.txt"], CancellationToken.None);

        Assert.False(resolved);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_task_file_is_told_how_to_get_an_answer_and_that_way_works()
    {
        using var repo = await RepoAsync();
        repo.Write(".autopilot/tasks/001-hello.md", "# Say hello\nLabels: security\nAdd hello.txt.\n");
        var files = await PipelineAsync(repo, null);

        var held = Assert.Single(await files.TriageAsync("001", CancellationToken.None));

        Assert.Equal(TriageLabel.NeedsHuman, held.Triage!.Label);
        Assert.Contains("autopilot task import-files", held.Triage.Reason, StringComparison.Ordinal);

        var tasks = Tasks();
        await new TaskSyncService(tasks, new FileTaskTracker(new LocalWorkItemSource(repo.Root))).ImportAsync(CancellationToken.None);
        var task = Assert.Single(tasks.List());
        var pipeline = await PipelineAsync(repo, tasks);
        await pipeline.TriageAsync(task.Id, CancellationToken.None);
        TriageAnswer.Record(tasks, task.Number, "Only the greeting.", "ihor");
        var answered = Assert.Single(await pipeline.TriageAsync(task.Id, CancellationToken.None));

        Assert.Equal(TriageLabel.AgentReady, answered.Triage!.Label);
    }
}
