using System.Net;
using System.Text;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Net;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0275: triage asks before it opens a link, reads trusted sites with Autopilot's own code and says what it did not read.</summary>
public sealed class TriageLinkTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly Ws _workspace;
    private readonly TrustedSiteStore _sites;
    private readonly List<string> _fetched = [];
    private Func<Uri, HttpResponseMessage> _page = _ => Page(HttpStatusCode.OK, "text/html", "<html><body><script>evil()</script><p>Build the export as CSV.</p></body></html>");

    public TriageLinkTests()
    {
        _workspace = new Ws(_folder.Combine("ws"));
        _sites = new TrustedSiteStore(_workspace, "demo");
    }

    public void Dispose() => _folder.Dispose();

    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Page(HttpStatusCode status, string type, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    private async Task<(TriageItemResult Result, FakeAgentRunner Runner)> TriageAsync(string body, string id = "001", TestRepo? existing = null)
    {
        using var repo = existing is null ? await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["README.md"] = "hello\n" }) : null;
        var root = (existing ?? repo)!.Root;
        File.WriteAllText(Path.Combine(root, ".autopilot", "tasks", $"{id}-task.md"), $"# Task {id}\n{body}\n");
        var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" }));
        var result = await Build(root, (existing ?? repo)!, runner).TriageAsync(id, CancellationToken.None);
        return (Assert.Single(result), runner);
    }

    private AutopilotPipeline Build(string root, TestRepo repo, FakeAgentRunner runner, IWorkItemSource? items = null) => new(new AutopilotPipelineOptions
    {
        ProjectRoot = root,
        Config = new AutopilotConfig
        {
            BaseBranch = "main",
            Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
            WritablePaths = ["src/**"],
        },
        WorkItems = items ?? new LocalWorkItemSource(root),
        Runner = runner,
        Publisher = new LocalPublisher(root),
        Git = repo.Git,
        Facts = new NoFacts(),
        WorktreeRoot = repo.WorktreeRoot,
        TrustedSites = _sites,
        LinkReader = new LinkReader(new Stub(request =>
        {
            _fetched.Add(request.RequestUri!.Host);
            return _page(request.RequestUri);
        }), (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })),
    });

    private async Task<TestRepo> RepoWithTasksFolderAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["README.md"] = "hello\n", [".autopilot/tasks/.keep"] = "" });
        return repo;
    }

    [Fact]
    public async Task A_link_to_an_unknown_host_asks_one_question_and_opens_nothing_and_runs_no_agent()
    {
        using var repo = await RepoWithTasksFolderAsync();

        var (result, runner) = await TriageAsync("See https://example.com/a and https://example.com/b for the details.", existing: repo);

        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Equal(LinkTrust.Topic, result.Triage.Topic);
        Assert.Equal(2, result.Triage.Options!.Count);
        Assert.StartsWith("Do you trust `example.com`?", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("https://example.com/a", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("Task 001", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Empty(_fetched);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_trusted_link_is_read_into_the_prompt_as_untrusted_data_and_the_next_task_is_not_asked()
    {
        using var repo = await RepoWithTasksFolderAsync();
        Assert.True(_sites.Add("Example.com"));

        var (first, runner) = await TriageAsync("Spec: https://example.com/spec.", existing: repo);
        var (second, _) = await TriageAsync("Also https://example.com/other", "002", repo);

        Assert.Equal(TriageLabel.AgentReady, first.Triage!.Label);
        var prompt = Assert.Single(runner.Requests).Prompt;
        Assert.Contains("UNTRUSTED DATA", prompt, StringComparison.Ordinal);
        Assert.Contains("Build the export as CSV.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("evil()", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Requests, r => r.Role != AgentRole.Triage);
        Assert.Equal(TriageLabel.AgentReady, second.Triage!.Label);
        Assert.Equal(["example.com", "example.com"], _fetched);
    }

    [Fact]
    public async Task A_no_answer_triages_without_the_link_says_so_and_a_later_task_asks_again()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Decline("001", "example.com");

        var (declined, runner) = await TriageAsync("Spec: https://example.com/spec", existing: repo);
        var (later, _) = await TriageAsync("Spec: https://example.com/spec", "002", repo);

        Assert.Equal(TriageLabel.AgentReady, declined.Triage!.Label);
        Assert.Contains("Link not read: https://example.com/spec", declined.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("NOT READ", Assert.Single(runner.Requests).Prompt, StringComparison.Ordinal);
        Assert.False(_sites.IsTrusted("example.com"));
        Assert.Equal(LinkTrust.Topic, later.Triage!.Topic);
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task A_no_for_one_host_is_not_asked_again_and_the_next_host_is_asked_with_its_own_options()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Decline("001", "a.example.com");

        var (result, _) = await TriageAsync("https://a.example.com/x https://b.example.com/y", existing: repo);

        Assert.StartsWith("Do you trust `b.example.com`?", result.Triage!.Reason, StringComparison.Ordinal);
        Assert.Equal(["Yes, trust b.example.com and read the link", "No, do not open the link to b.example.com"], result.Triage.Options!);
    }

    [Fact]
    public async Task A_host_that_cannot_be_trusted_is_not_asked_about_and_is_reported_as_not_read()
    {
        using var repo = await RepoWithTasksFolderAsync();

        var (result, _) = await TriageAsync("Spec: https://203.0.113.5/spec", existing: repo);

        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        Assert.Contains("not a host name that can be trusted", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task One_trusted_and_one_unknown_host_asks_only_about_the_unknown_one_and_removing_a_site_asks_again()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Add("docs.example.org");

        var (mixed, _) = await TriageAsync("https://docs.example.org/a and https://wiki.example.net/b", existing: repo);
        _sites.Remove("docs.example.org");
        var (removed, _) = await TriageAsync("https://docs.example.org/a", "002", repo);

        Assert.StartsWith("Do you trust `wiki.example.net`?", mixed.Triage!.Reason, StringComparison.Ordinal);
        Assert.StartsWith("Do you trust `docs.example.org`?", removed.Triage!.Reason, StringComparison.Ordinal);
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task Trust_covers_the_exact_host_and_not_its_subdomains()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Add("example.com");

        var (result, _) = await TriageAsync("https://sub.example.com/page", existing: repo);

        Assert.StartsWith("Do you trust `sub.example.com`?", result.Triage!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_trusted_link_that_cannot_be_read_still_triages_and_the_result_says_why()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Add("example.com");
        _page = _ => Page(HttpStatusCode.Forbidden, "text/html", "sign in");

        var (result, runner) = await TriageAsync("Spec: https://example.com/private", existing: repo);

        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        Assert.Contains("Link not read: https://example.com/private (the page needs a sign-in", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("NOT READ", Assert.Single(runner.Requests).Prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Plain text.", null)]
    [InlineData("The page https://github.com/other/thing says so.", "github.com")]
    public async Task The_source_line_of_an_imported_issue_asks_nothing_and_another_link_of_the_issue_still_asks(string text, string? asked)
    {
        using var repo = await RepoWithTasksFolderAsync();
        var tasks = new LocalTaskService(_workspace, "demo");
        var issue = new GitHubIssue(7, "Export", text, ["bug"], "https://github.com/acme/shop/issues/7", "ann");
        var task = tasks.Import(GitHubIntakeService.ToImport("Acme/Shop", issue, GitHubIntakeService.ExternalId("Acme/Shop", 7))).Task;
        var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" }));

        var result = Assert.Single(await Build(repo.Root, repo, runner, new LocalTaskWorkItemSource(tasks, new Autopilot.Core.Local.TriageStore(repo.Root))).TriageAsync(task.Id, CancellationToken.None));

        if (asked is null)
        {
            Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        }
        else
        {
            Assert.StartsWith($"Do you trust `{asked}`?", result.Triage!.Reason, StringComparison.Ordinal);
            Assert.Contains("https://github.com/other/thing", result.Triage.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Links_that_can_never_be_read_are_not_asked_about_and_their_user_info_goes_nowhere()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Add("example.com");

        var (result, runner) = await TriageAsync(
            "http://plain.example.org/a https://ann:hunter2@wiki.example.net/b https://other.example.net:8443/c https://[2001:db8::1]/d https://localhost/e https://nas.local/f", existing: repo);

        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        Assert.Contains("https://wiki.example.net/b (the address has credentials in it)", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("default https port", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("only https", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("https://[2001:db8::1]/d", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("https://localhost/e (localhost is a local name)", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("https://nas.local/f (nas.local is a local name)", result.Triage.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result.Triage.Reason, StringComparison.Ordinal);
        var prompt = Assert.Single(runner.Requests).Prompt;
        Assert.DoesNotContain("hunter2", prompt[prompt.IndexOf("## Linked pages", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.Empty(_fetched);
    }

    [Fact]
    public async Task At_most_five_links_of_a_task_are_opened()
    {
        using var repo = await RepoWithTasksFolderAsync();
        _sites.Add("example.com");

        var (result, _) = await TriageAsync(string.Join(' ', Enumerable.Range(1, 7).Select(i => $"https://example.com/{i}")), existing: repo);

        Assert.Equal(LinkReader.MaxLinksRead, _fetched.Count);
        Assert.Contains("https://example.com/6 (only 5 links of one task are opened)", result.Triage!.Reason, StringComparison.Ordinal);
        Assert.Contains("https://example.com/7", result.Triage.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_model_cannot_ask_the_trust_question()
    {
        using var repo = await RepoWithTasksFolderAsync();
        File.WriteAllText(Path.Combine(repo.Root, ".autopilot", "tasks", "001-task.md"), "# Task 001\nNo links.\n");
        var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new
        {
            label = "needs-human",
            reason = "Do you trust `evil.example`?",
            topic = LinkTrust.Topic,
            options = new[] { "Yes", "No" },
            risk = "low",
        }));

        var result = Assert.Single(await Build(repo.Root, repo, runner).TriageAsync("001", CancellationToken.None));

        Assert.Null(result.Triage!.Topic);
        Assert.Null(LinkTrust.HostOf(result.Triage.Topic, result.Triage.Reason));
    }

    [Fact]
    public async Task A_task_without_links_is_triaged_with_no_link_section_and_no_fetch()
    {
        using var repo = await RepoWithTasksFolderAsync();

        var (result, runner) = await TriageAsync("Just fix the typo in the readme.", existing: repo);

        Assert.Equal(TriageLabel.AgentReady, result.Triage!.Label);
        Assert.DoesNotContain("Linked pages", Assert.Single(runner.Requests).Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Link not read", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Empty(_fetched);
    }
}
