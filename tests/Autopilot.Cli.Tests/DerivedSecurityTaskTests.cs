using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0312: a task made from a labelled one has the label and waits for its own answer.</summary>
public sealed class DerivedSecurityTaskTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private LocalTaskService Tasks() => new(new Workspace(_temp.Combine("ws")), "demo");

    private static PipelinePoolTasks PoolTasks(TestRepo repo, LocalTaskService tasks, AutopilotPipeline? pipeline = null)
    {
        var triage = new TriageStore(repo.Root);
        return new PipelinePoolTasks(pipeline!, new LocalTaskWorkItemSource(tasks, triage), triage, tasks, new GitClient(repo.Root), new AutopilotConfig(), null);
    }

    private static int Number(string id) => int.Parse(id.TrimStart('#'), System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_child_of_a_split_at_the_end_of_the_budget_waits_although_its_parent_was_answered()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" }, WritablePaths = ["**"] }, repo.Root);
        var tasks = Tasks();
        var parent = tasks.Add("Big task", "Text", ["security"]);
        tasks.AppendHistory(parent.Number, LocalTaskService.HistoryKind.Triage, "Triage: needs-human (low risk).", "How many?");
        TriageAnswer.Record(tasks, parent.Number, "Five.", "ihor");
        var runner = new FakeAgentRunner((request, _) => request.Role == AgentRole.Triage
            ? FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" })
            : throw new InvalidOperationException("No agent may work on a child nobody answered."));
        var context = new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null)
        {
            DoctorChecksTools = false,
            RunnerFactory = () => runner,
            WorktreeRoot = repo.WorktreeRoot,
        };
        var pipeline = await ProjectServices.CreatePipelineAsync(repo.Root, context, CancellationToken.None, tasks: tasks);
        var pool = PoolTasks(repo, tasks, pipeline);

        var ids = await pool.SplitAsync(parent.Id, [new BudgetSubtask("One", "Text"), new BudgetSubtask("Two", "Text")], CancellationToken.None);

        Assert.All(ids!, id => Assert.Contains("security", tasks.Get(Number(id))!.Labels));
        var child = ids![0];
        Assert.Contains("no answer of a person was found", await pool.SecurityHoldAsync(child, CancellationToken.None), StringComparison.Ordinal);
        await pipeline.TriageAsync(child, CancellationToken.None);
        Assert.Equal(ImplementOutcome.NotReady, (await pipeline.ImplementAsync(child, CancellationToken.None)).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bug_the_pool_files_about_a_task_takes_its_label(bool labelled)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var tasks = Tasks();
        var failed = tasks.Add("Say hello", "Add hello.txt.", labelled ? ["security"] : []);

        var id = await PoolTasks(repo, tasks).CreateBugAsync(failed.Id, "A defect", "Found while it failed.", CancellationToken.None);

        Assert.Equal(labelled, tasks.Get(Number(id))!.Labels.Contains("security"));
    }

    [Fact]
    public void A_task_added_under_a_labelled_task_takes_its_label()
    {
        var tasks = Tasks();
        var parent = tasks.Add("Big task", "Text", ["Security"]);

        var child = tasks.AddChild(parent.Number, "One", "Text", ["bug"]);

        Assert.Equal(["bug", "security"], child.Labels.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_flaky_test_task_filed_from_the_run_of_a_labelled_task_takes_its_label()
    {
        var tasks = Tasks();
        var running = tasks.Add("Say hello", "Add hello.txt.", ["security"]);

        for (var i = 0; i < Autopilot.Core.Gate.FlakyTestStore.Threshold; i++)
        {
            ProjectServices.RecordFlaky(tasks, ["Tests.Flaky"], running.Id);
        }

        Assert.Contains("security", Assert.Single(tasks.List(), t => t.Labels.Contains("flaky-test")).Labels);
    }

    [Fact]
    public async Task A_task_file_that_runs_through_the_pool_is_not_told_to_answer_it_by_its_file_number()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var item = new WorkItem("001", "Say hello", "Add hello.txt.", ["security"]);
        var state = new PoolStateStore(new Workspace(_temp.Combine("ws")), "demo");
        var files = new LocalWorkItemSource(repo.Root);

        foreach (var source in new IWorkItemSource[] { files, new PoolNotesWorkItemSource(files, state), new LocalTriageRecordingSource(files) })
        {
            var held = await ReasonAsync(repo, item, o => o with { WorkItems = source, EarlierQuestions = _ => [], LocalAnswers = null });

            Assert.Contains("A task file keeps no history", held, StringComparison.Ordinal);
            Assert.DoesNotContain("task answer 001", held, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_tracker_folder_that_is_not_a_project_is_told_to_register_it()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var item = new WorkItem("4321", "Sign out", "Add a button.", ["security"]);

        var held = await ReasonAsync(repo, item, o => o with { WorkItems = new OneItem(item), EarlierQuestions = null, LocalAnswers = null });

        Assert.Contains("autopilot project add", held, StringComparison.Ordinal);
        Assert.DoesNotContain("A task file", held, StringComparison.Ordinal);
    }

    private sealed class OneItem(WorkItem item) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(item);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    // Why the pipeline holds this item, with its answers wired as the given options say.
    private static async Task<string> ReasonAsync(TestRepo repo, WorkItem item, Func<AutopilotPipelineOptions, AutopilotPipelineOptions> adjust)
    {
        ConfigLoader.Save(new AutopilotConfig(), repo.Root);
        var context = new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null) { DoctorChecksTools = false, WorktreeRoot = repo.WorktreeRoot };
        var pipeline = await ProjectServices.CreatePipelineAsync(repo.Root, context, CancellationToken.None, adjustOptions: adjust);
        return (await pipeline.HoldUnansweredSecurityAsync(item, CancellationToken.None))!;
    }
}
