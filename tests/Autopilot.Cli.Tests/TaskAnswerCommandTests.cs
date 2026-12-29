using Autopilot.AzureDevOps;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;
using Autopilot.Core.Gate;
using Autopilot.Core.Facts;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Issue 703: <c>task answer</c> records the answer to a triage question by option number, on a local and on a tracker project.</summary>
public sealed class TaskAnswerCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly AzureDevOpsWorkItemCommandTests.FakeWorkItemClient _client = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    // The tracker's side of item 4321: its comments are empty and its one work item is "Sign out".
    private sealed class TrackerItem : HttpMessageHandler
    {
        public string Tags { get; init; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal)
                ? "{\"count\":0,\"comments\":[]}"
                : System.Text.Json.JsonSerializer.Serialize(new
                {
                    count = 1,
                    value = new[] { new { id = 4321, rev = 1, fields = new Dictionary<string, object> { ["System.Title"] = "Sign out", ["System.Description"] = "<p>Add a button</p>", ["System.State"] = "Active", ["System.WorkItemType"] = "Task", ["System.Tags"] = Tags } } },
                });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private FakeAgentRunner? _runner;
    private string _tags = string.Empty;
    private string? _worktreeRoot;

    private string WorkspacePath => _temp.Combine("ws");

    private string DataFolder => Path.Combine(WorkspacePath, "projects", "demo");

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            AzureDevOps = new AzureDevOpsModuleOptions { Tokens = new AzureDevOpsWorkItemCommandTests.FixedToken(), Handler = new TrackerItem { Tags = _tags } },
            AzureDevOpsClient = _client,
            RunnerFactory = _runner is null ? null : () => _runner,
            WorktreeRoot = _worktreeRoot,
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        };
        var exit = await CliApp.RunAsync([.. args, "--project", "demo", "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> SetUpAsync(string source)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "class A {}" });
        var output = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--source", source, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false }));
        if (source == ProjectRegistry.AzureDevOpsSource)
        {
            ConfigLoader.Save(new AutopilotConfig
            {
                Modules = new ModulesConfig
                {
                    WorkItems = new ModuleConfig
                    {
                        Type = "azure-devops",
                        Settings = new Dictionary<string, string> { ["organizationUrl"] = "https://dev.azure.com/contoso", ["project"] = "Shop", ["repository"] = "shop-api" },
                    },
                },
            }, repo.Root, DataFolder);
        }

        return repo;
    }

    private LocalTaskService Tasks() => new(new Workspace(WorkspacePath), "demo");

    private async Task StoreQuestionAsync(string repoRoot, string itemId)
    {
        var item = new WorkItem(itemId, "Sign out", "Add a button", []);
        await new TriageStore(repoRoot, DataFolder).SaveAsync(item, new TriageResult(TriageLabel.NeedsHuman, "Where does it go?", [], RiskLevel.Low, ["Header menu", "Footer"], 1), CancellationToken.None);
    }

    private string ResolveItem(TestRepo repo, string given, string? source = null)
    {
        var workspace = new Workspace(WorkspacePath);
        return Autopilot.Cli.Commands.PipelineCommands.ResolveItemId(new ProjectTarget(repo.Root, DataFolder, new ProjectRegistry(workspace).Get("demo"), workspace), given, source);
    }

    [Fact]
    public async Task Triage_implement_and_investigate_take_a_task_number_or_a_tracker_id_on_a_tracker_project()
    {
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        var copy = Tasks().Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;

        Assert.Equal("4321", ResolveItem(repo, copy.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("4321", ResolveItem(repo, "#" + copy.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("4321", ResolveItem(repo, "4321"));
        var number = copy.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(number, ResolveItem(repo, number, "local"));
        var unknown = Assert.Throws<UsageException>(() => ResolveItem(repo, "99999"));
        Assert.Contains("tracker id or an Autopilot task number", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_task_number_without_a_tracker_id_is_named_in_the_error()
    {
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        var local = Tasks().Add("Local only");
        var error = Assert.Throws<UsageException>(() => ResolveItem(repo, local.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Contains("has no tracker id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_local_project_passes_the_id_through()
    {
        using var repo = await SetUpAsync(ProjectRegistry.LocalSource);
        Assert.Equal("44", ResolveItem(repo, "44"));
    }

    [Fact]
    public async Task On_a_tracker_project_the_option_is_recorded_as_a_local_comment_and_nothing_is_posted()
    {
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        var copy = Tasks().Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;
        await StoreQuestionAsync(repo.Root, "4321");

        var result = await RunAsync("task", "answer", "4321", "--option", "2", "--note", "Footer is fine.", "--no-triage");

        Assert.Equal(0, result.Exit);
        var comment = Assert.Single(Tasks().Show(copy.Number)!.Comments);
        Assert.Equal("Answer to the triage question:\n\nOption B: Footer\n\nFooter is fine.", comment.Body);
        Assert.Equal("Add a button", Tasks().Get(copy.Number)!.Body);
        Assert.Equal(["Answer to the triage question:\n\nOption B: Footer\n\nFooter is fine."], ProjectServices.LocalAnswersOf(Tasks(), "4321"));
        Assert.Empty(_client.Comments);
        Assert.Contains("nothing was written to the tracker", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_a_tracker_copy_the_re_triage_reads_the_answer_reports_it_and_reruns_a_question_asked_again()
    {
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        _worktreeRoot = repo.WorktreeRoot;
        var copy = Tasks().Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;
        await StoreQuestionAsync(repo.Root, "4321");
        var prompts = new List<string>();
        _runner = new FakeAgentRunner((request, _) =>
        {
            prompts.Add(request.Prompt);
            return FakeAgentRunner.Answer(new { label = "needs-human", reason = $"Where does it go? (ask {prompts.Count})", options = new[] { "Header menu", "Footer" }, recommended = 1, risk = "low" });
        });

        var answered = await RunAsync("task", "answer", "4321", "--option", "2", "--note", "Footer is fine.", "--no-pool");

        Assert.True(answered.Exit == 0, answered.Out + answered.Err);
        Assert.True(answered.Out.Contains("Local answers in the triage prompt: 1.", StringComparison.Ordinal), answered.Out);
        Assert.Contains("The question was asked again although it was answered", answered.Out, StringComparison.Ordinal);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Questions already answered", prompts[0], StringComparison.Ordinal);
        Assert.Contains("Footer is fine.", prompts[0], StringComparison.Ordinal);
        Assert.Contains("This question was already answered", prompts[1], StringComparison.Ordinal);
        var stored = await new TriageStore(repo.Root, DataFolder).LoadRecordAsync("4321", CancellationToken.None);
        Assert.Equal("Where does it go? (ask 2)", stored!.Result.Reason);

        prompts.Clear();
        var again = await RunAsync("triage", "4321", "--record", "local");

        Assert.Equal(0, again.Exit);
        Assert.Contains("Local answers in the triage prompt: 1.", again.Out, StringComparison.Ordinal);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Footer is fine.", prompts[0], StringComparison.Ordinal);
        Assert.NotEmpty(Tasks().Show(copy.Number)!.Comments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pool_run_on_a_tracker_project_holds_a_security_task_only_when_its_copy_carries_an_answer(bool answered)
    {
        // ADR 0307: the pool reads the answers on the local copy of the tracker item, like triage, implement and run.
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        _worktreeRoot = repo.WorktreeRoot;
        _tags = "security";
        ConfigLoader.Save(ConfigLoader.Load(repo.Root, DataFolder) with
        {
            Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" },
            WritablePaths = ["src/**"],
        }, repo.Root, DataFolder);
        var copy = Tasks().Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;
        if (answered)
        {
            TriageAnswer.Record(Tasks(), copy.Number, "Only the header menu.", "ihor", trackerCopy: true);
        }

        var prompts = new List<string>();
        _runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    prompts.Add(request.Prompt);
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "A button" }, risk = "low" });
                case AgentRole.Implementer:
                    Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "src"));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "button.cs"), "class Button {}\n");
                    return FakeAgentRunner.Answer(new { summary = "Added.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
                default:
                    return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });
        var added = await RunAsync("pool", "add", "4321");
        Assert.True(added.Exit == 0, added.Out + added.Err);

        var run = await RunAsync("pool", "run", "--unattended");

        var all = run.Out + run.Err;
        Assert.True(run.Exit == 0, all);
        var parked = new PoolStateStore(new Workspace(WorkspacePath), "demo").Parked();
        Assert.True(prompts.Count > 0, all);
        Assert.Equal(answered, prompts[0].Contains(PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal));
        if (answered)
        {
            var held = Assert.Single(parked);
            Assert.Equal(ParkCodes.Name(ParkCode.NeedsPersonReview), held.Code);
            Assert.Contains("made agent-ready by a person's answer or comment", held.Reason, StringComparison.Ordinal);
        }
        else
        {
            Assert.Single(parked);
            var stored = await new TriageStore(repo.Root, DataFolder).LoadAsync("4321", CancellationToken.None);
            Assert.Equal(TriageLabel.NeedsHuman, stored!.Label);
            Assert.Contains("no answer of a person was found", stored.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain(_runner.Requests, r => r.Role == AgentRole.Implementer);
        }
    }

    [Fact]
    public async Task Post_sends_the_answer_to_the_tracker_item_only_when_asked()
    {
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        Tasks().Import(new TaskImport("4321", "Sign out", "Add a button", [], false));
        await StoreQuestionAsync(repo.Root, "4321");

        var result = await RunAsync("task", "answer", "4321", "--option", "1", "--post", "--no-triage");

        Assert.Equal(0, result.Exit);
        var posted = Assert.Single(_client.Comments);
        Assert.Equal(4321, posted.Id);
        Assert.Contains("Option A: Header menu", posted.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_option_that_does_not_exist_and_an_empty_answer_are_refused_and_record_nothing()
    {
        using var repo = await SetUpAsync(ProjectRegistry.AzureDevOpsSource);
        var copy = Tasks().Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;
        await StoreQuestionAsync(repo.Root, "4321");

        var tooBig = await RunAsync("task", "answer", "4321", "--option", "3", "--no-triage");
        var none = await RunAsync("task", "answer", "4321", "--no-triage");

        Assert.NotEqual(0, tooBig.Exit);
        Assert.Contains("There is no option 3", tooBig.Err, StringComparison.Ordinal);
        Assert.NotEqual(0, none.Exit);
        Assert.Empty(Tasks().Show(copy.Number)!.Comments);
    }

    private static string DependencyReason(string root) => $"depends on a task that did not finish (task {root} was parked)";

    [Fact]
    public async Task A_parked_task_is_put_back_with_the_dependents_parked_behind_it_and_other_parks_stay()
    {
        using var repo = await SetUpAsync(ProjectRegistry.LocalSource);
        var task = Tasks().Add("Sign out", "Add a button", [], "ihor");
        await StoreQuestionAsync(repo.Root, task.Id);
        var state = new PoolStateStore(new Workspace(WorkspacePath), "demo");
        var now = DateTimeOffset.UtcNow;
        state.Park(task.Id, "needs-human", "Where does it go?", now);
        state.Park("90", null, DependencyReason(task.Id), now, ParkCode.DependencyParked);
        state.Park("91", null, DependencyReason("90"), now, ParkCode.DependencyParked);
        state.Park("92", null, "Needs a person", now, ParkCode.NotReady);
        var pool = new PoolService(new Workspace(WorkspacePath), "demo");
        pool.Add("90");

        var result = await RunAsync("task", "answer", task.Id, "--option", "1", "--no-triage");

        Assert.Equal(0, result.Exit);
        Assert.Equal(new[] { task.Id, "90", "91" }.Order(), pool.List().Select(p => p.WorkItemId).Order());
        Assert.Equal(["92"], state.Parked().Select(p => p.WorkItemId).ToArray());
        Assert.Equal(3, result.Out.Split('\n').Count(l => l.Contains("is back in the pool", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task No_pool_and_a_task_that_was_not_in_the_pool_leave_the_pool_and_the_parked_list_alone()
    {
        using var repo = await SetUpAsync(ProjectRegistry.LocalSource);
        var parkedTask = Tasks().Add("Sign out", "Add a button", [], "ihor");
        var freeTask = Tasks().Add("Other", "Add another", [], "ihor");
        await StoreQuestionAsync(repo.Root, parkedTask.Id);
        await StoreQuestionAsync(repo.Root, freeTask.Id);
        var state = new PoolStateStore(new Workspace(WorkspacePath), "demo");
        state.Park(parkedTask.Id, "needs-human", "Where does it go?", DateTimeOffset.UtcNow);
        state.Park("90", null, DependencyReason(parkedTask.Id), DateTimeOffset.UtcNow, ParkCode.DependencyParked);

        var noPool = await RunAsync("task", "answer", parkedTask.Id, "--option", "1", "--no-triage", "--no-pool");
        var notQueued = await RunAsync("task", "answer", freeTask.Id, "--option", "1", "--no-triage");

        Assert.Equal(0, noPool.Exit);
        Assert.Equal(0, notQueued.Exit);
        Assert.Equal([parkedTask.Id, "90"], state.Parked().Select(p => p.WorkItemId).Order().ToArray());
        Assert.Empty(new PoolService(new Workspace(WorkspacePath), "demo").List());
        Assert.DoesNotContain("back in the pool", noPool.Out + notQueued.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_about_a_site_takes_no_from_this_command_and_never_yes()
    {
        using var repo = await SetUpAsync(ProjectRegistry.LocalSource);
        var task = Tasks().Add("Sign out", "See https://example.com/spec", [], "ihor");
        var item = LocalTaskWorkItemSource.ToItem(task);
        await new TriageStore(repo.Root, DataFolder).SaveAsync(item, Autopilot.Core.Net.LinkTrust.Question("example.com", new Uri("https://example.com/spec"), item), CancellationToken.None);
        var sites = new Autopilot.Core.Net.TrustedSiteStore(new Workspace(WorkspacePath), "demo");

        var yes = await RunAsync("task", "answer", task.Id, "--option", "1", "--no-triage");
        var words = await RunAsync("task", "answer", task.Id, "--note", "yes, trust it", "--no-triage");

        Assert.NotEqual(0, yes.Exit);
        Assert.NotEqual(0, words.Exit);
        Assert.Contains("web Inbox", yes.Err, StringComparison.Ordinal);
        Assert.Contains("Settings", yes.Err, StringComparison.Ordinal);
        Assert.Empty(Tasks().Show(task.Number)!.Comments);

        var no = await RunAsync("task", "answer", task.Id, "--option", "2", "--no-triage");

        Assert.Equal(0, no.Exit);
        Assert.Empty(sites.List());
        Assert.True(sites.IsDeclined(task.Id, "example.com"));
        Assert.Single(Tasks().Show(task.Number)!.Comments);
    }

    [Fact]
    public async Task On_a_local_project_the_answer_is_a_comment_and_a_section_of_the_text_like_the_Inbox_saves_it()
    {
        using var repo = await SetUpAsync(ProjectRegistry.LocalSource);
        var task = Tasks().Add("Sign out", "Add a button", [], "ihor");
        await StoreQuestionAsync(repo.Root, task.Id);

        var result = await RunAsync("task", "answer", task.Id, "--option", "1", "--no-triage");

        Assert.Equal(0, result.Exit);
        Assert.StartsWith("Answer to the triage question:", Assert.Single(Tasks().Show(task.Number)!.Comments).Body, StringComparison.Ordinal);
        Assert.Contains("## Answer from a person\n\nOption A: Header menu", Tasks().Get(task.Number)!.Body, StringComparison.Ordinal);
        var post = await RunAsync("task", "answer", task.Id, "--note", "x", "--post", "--no-triage");
        Assert.NotEqual(0, post.Exit);
        Assert.Single(Tasks().Show(task.Number)!.Comments);
    }
}
