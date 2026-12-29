using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>#823: the link planner proposes depends-on links, code refuses circles, and only confirmed links become labels.</summary>
public sealed class DependencyLinksTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));

    public DependencyLinksTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(_workspace).Add(new NewProject("shop", repo));
        _tasks = new LocalTaskService(_workspace, "shop");
        _state = new PoolStateStore(_workspace, "shop");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    // A is the task that adds an API, B uses it, C is unrelated.
    private (string A, string B, string C) Group()
    {
        var a = _tasks.Add("Add the export API", "Adds IExport.\nPaths: src/Export/**");
        var b = _tasks.Add("Show the export button", "Calls IExport.\nPaths: src/Ui/**");
        var c = _tasks.Add("Fix a typo in the readme", "Paths: docs/**");
        return (a.Id, b.Id, c.Id);
    }

    [Fact]
    public void The_shared_reader_resolves_a_depends_on_id_for_local_github_and_tracker_tasks()
    {
        // 1: local, 2: imported from GitHub issue 1052, 3: copy of tracker item 15361.
        var local = _tasks.Add("Local", "");
        var github = _tasks.Import(new TaskImport("github:acme/app#1052", "From GitHub", "", [], false)).Task;
        var tracker = _tasks.Import(new TaskImport("15361", "From tracker", "", [], false)).Task;
        var githubNumber = github.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(local.Id, DependencyIds.Resolve(ProjectRegistry.LocalSource, _tasks, local.Id));
        Assert.Equal(githubNumber, DependencyIds.Resolve(ProjectRegistry.LocalSource, _tasks, githubNumber));
        Assert.Null(DependencyIds.Resolve(ProjectRegistry.LocalSource, _tasks, "1052"));
        Assert.Equal(githubNumber, DependencyIds.Alternative(ProjectRegistry.LocalSource, _tasks, "1052"));
        Assert.Null(DependencyIds.Alternative(ProjectRegistry.LocalSource, _tasks, "77"));

        Assert.Equal("15361", DependencyIds.Resolve("tracker", _tasks, "15361"));
        Assert.Null(DependencyIds.Resolve("tracker", _tasks, tracker.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("15361", DependencyIds.Alternative("tracker", _tasks, tracker.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private sealed class Planner(params ProposedLink[] links) : IPoolMaster
    {
        public List<LinkPlanTask> Seen { get; } = [];

        public Task<LinkProposal> ProposeLinksAsync(IReadOnlyList<LinkPlanTask> tasks, CancellationToken ct)
        {
            Seen.AddRange(tasks);
            return Task.FromResult(new LinkProposal(links));
        }

        public Task<MasterAnswer> DecideAsync(MasterQuestion question, CancellationToken ct) => throw new NotSupportedException();

        public Task<FailureVerdict> ClassifyFailureAsync(FailureInfo failure, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_task_that_uses_the_api_of_another_gets_one_proposal_and_the_unrelated_task_none()
    {
        var (a, b, c) = Group();
        var planner = new Planner(new ProposedLink(b, a, "B calls IExport that A adds."));

        var plan = await new LinkPlanService(_tasks).PlanAsync([a, b, c], planner, CancellationToken.None);

        var link = Assert.Single(plan.Links);
        Assert.Equal((b, a), (link.Task, link.DependsOn));
        Assert.Equal("B calls IExport that A adds.", link.Reason);
        Assert.Empty(plan.Refused);
        Assert.Equal(3, planner.Seen.Count);
        Assert.Equal(["src/Export/**"], planner.Seen[0].DeclaredPaths);
        Assert.DoesNotContain(plan.Links, l => l.Task == c || l.DependsOn == c);
    }

    [Fact]
    public async Task Planning_changes_no_task()
    {
        var (a, b, c) = Group();
        var before = new[] { a, b, c }.Select(id => _tasks.Get(int.Parse(id))!).ToList();

        await new LinkPlanService(_tasks).PlanAsync([a, b, c], new Planner(new ProposedLink(b, a, "x")), CancellationToken.None);

        Assert.Equal(before.Select(t => (t.Labels, t.UpdatedAt)), new[] { a, b, c }.Select(id => _tasks.Get(int.Parse(id))!).Select(t => (t.Labels, t.UpdatedAt)));
    }

    [Fact]
    public async Task Apply_adds_a_label_only_for_the_links_it_is_given()
    {
        var (a, b, c) = Group();

        var result = await new LinkPlanService(_tasks).Apply([new ProposedLink(b, a, "x")], [a, b, c], CancellationToken.None);

        Assert.Single(result.Links);
        Assert.Contains("depends-on:" + a, _tasks.Get(int.Parse(b))!.Labels);
        Assert.Empty(_tasks.Get(int.Parse(a))!.Labels);
        Assert.Empty(_tasks.Get(int.Parse(c))!.Labels);
    }

    [Fact]
    public async Task A_link_that_closes_a_circle_is_refused_in_code_and_adds_no_label()
    {
        var (a, b, c) = Group();
        _tasks.ChangeLabels(int.Parse(a), ["depends-on:" + b], null);   // A already depends on B
        var planner = new Planner(new ProposedLink(b, a, "B needs A."));
        var service = new LinkPlanService(_tasks);

        var plan = await service.PlanAsync([a, b, c], planner, CancellationToken.None);
        var applied = await service.Apply([new ProposedLink(b, a, "B needs A.")], [a, b, c], CancellationToken.None);

        Assert.Empty(plan.Links);
        var refused = Assert.Single(plan.Refused);
        Assert.Contains("circle", refused.Why);
        Assert.Empty(applied.Links);
        Assert.Single(applied.Refused);
        Assert.Empty(_tasks.Get(int.Parse(b))!.Labels);
    }

    [Fact]
    public void A_longer_circle_and_two_links_that_only_together_close_one_are_refused()
    {
        var tasks = new[]
        {
            new LinkPlanTask("1", "t", "", [], [], ["2"]),
            new LinkPlanTask("2", "t", "", [], [], ["3"]),
            new LinkPlanTask("3", "t", "", [], [], []),
            new LinkPlanTask("4", "t", "", [], [], []),
            new LinkPlanTask("5", "t", "", [], [], []),
        };

        var plan = DependencyLinks.Check(tasks, [
            new ProposedLink("3", "1", "closes 1 -> 2 -> 3 -> 1"),
            new ProposedLink("4", "5", "ok"),
            new ProposedLink("5", "4", "now 4 waits for 5, so this closes a circle")]);

        Assert.Equal(["4"], plan.Links.Select(l => l.Task));
        Assert.Equal(["3", "5"], plan.Refused.Select(l => l.Task));
        Assert.Contains("#1 -> #2 -> #3", plan.Refused[0].Why);
    }

    [Fact]
    public void Existing_links_duplicates_self_links_and_ids_outside_the_group_are_left_out()
    {
        var tasks = new[]
        {
            new LinkPlanTask("1", "t", "", [], [], ["2"]),
            new LinkPlanTask("2", "t", "", [], [], []),
            new LinkPlanTask("3", "t", "", [], [], []),
        };

        var plan = DependencyLinks.Check(tasks, [
            new ProposedLink("1", "2", "already there"),
            new ProposedLink("3", "3", "itself"),
            new ProposedLink("3", "99", "not in the group"),
            new ProposedLink("3", "2", "first"),
            new ProposedLink(" 3 ", "2", "again")]);

        Assert.Equal("first", Assert.Single(plan.Links).Reason);
        Assert.Empty(plan.Refused);
    }

    [Fact]
    public async Task In_autopilot_mode_the_links_are_added_each_as_a_decision_and_undo_removes_that_label()
    {
        var (a, b, c) = Group();
        var planner = new Planner(new ProposedLink(b, a, "B calls IExport that A adds."));

        var made = await new LinkPlanService(_tasks).PlanAndApplyAsync([a, b, c], planner, _state, _clock, CancellationToken.None);

        var decision = Assert.Single(made);
        Assert.Equal(DecisionKinds.DependsOn, decision.Kind);
        Assert.Equal(b, decision.WorkItemId);
        Assert.Equal("B calls IExport that A adds.", decision.Reason);
        Assert.Contains("depends-on:" + a, _tasks.Get(int.Parse(b))!.Labels);
        var stored = Assert.Single(_state.Decisions());
        Assert.Equal(DecisionKinds.DependsOn, stored.Kind);

        Assert.True(SelfAnsweredAudit.Undo(_state, new PoolService(_workspace, "shop"), _tasks, stored.Id, "person", _clock.GetUtcNow()));

        Assert.Empty(_tasks.Get(int.Parse(b))!.Labels);
        Assert.NotNull(_state.Decision(stored.Id)!.RevertedAt);
    }

    [Fact]
    public async Task A_planner_that_fails_adds_nothing()
    {
        var (a, b, c) = Group();
        var failing = new FailingPlanner();

        var made = await new LinkPlanService(_tasks).PlanAndApplyAsync([a, b, c], failing, _state, _clock, CancellationToken.None);
        var plan = await new LinkPlanService(_tasks).PlanAsync([a, b, c], failing, CancellationToken.None);

        Assert.Empty(made);
        Assert.Equal("no answer", plan.Error);
        Assert.Empty(_state.Decisions());
    }

    private sealed class FailingPlanner : IPoolMaster
    {
        public Task<LinkProposal> ProposeLinksAsync(IReadOnlyList<LinkPlanTask> tasks, CancellationToken ct) => Task.FromResult(new LinkProposal([], "no answer"));

        public Task<MasterAnswer> DecideAsync(MasterQuestion question, CancellationToken ct) => throw new NotSupportedException();

        public Task<FailureVerdict> ClassifyFailureAsync(FailureInfo failure, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void The_plan_store_keeps_a_result_per_token_and_refuses_a_token_that_names_a_path()
    {
        var store = new LinkPlanStore(_workspace, "shop");
        var token = LinkPlanStore.NewToken();

        store.Begin(token);
        Assert.Equal(LinkPlanResult.Running, store.Read(token)!.State);
        store.Complete(token, new LinkPlan([new ProposedLink("2", "1", "r")], [new RefusedLink("1", "2", "r", "circle")]));

        var done = store.Read(token)!;
        Assert.Equal(LinkPlanResult.Done, done.State);
        Assert.Equal("r", Assert.Single(done.Links).Reason);
        Assert.Equal("circle", Assert.Single(done.Refused).Why);
        Assert.False(LinkPlanStore.IsToken("..\\x"));
        Assert.Null(store.Read(LinkPlanStore.NewToken()));
    }

    [Fact]
    public void The_planner_prompt_lives_in_the_library_and_lists_every_task_with_paths_and_overlaps()
    {
        var tasks = new[]
        {
            new LinkPlanTask("1", "Add API", "Adds IExport.", ["src/Export/**"], [], []),
            new LinkPlanTask("2", "Use API", "Calls IExport.", [], ["src/Export/Ui/**"], ["1"]),
        };

        var prompt = PromptLibrary.LinkPlannerPrompt(tasks, DependencyLinks.OverlappingPairs(tasks));

        Assert.Contains("## Task 1: Add API", prompt);
        Assert.Contains("Write paths from triage: src/Export/Ui/**", prompt);
        Assert.Contains("Already depends on: 1", prompt);
        Assert.Contains("- 1 and 2", prompt);
        Assert.Contains("link planner", PromptLibrary.LinkPlannerSystemPrompt());
        Assert.Contains("dependsOn", PromptLibrary.LinkPlannerSchema());
    }
}
