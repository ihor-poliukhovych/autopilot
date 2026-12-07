using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web.Tests;

/// <summary>POST /kb/ask (task 728): one read-only run, a checked list of sources, and nothing written anywhere.</summary>
public sealed class KnowledgeAskApiTests
{
    private const string Url = "/api/projects/demo/kb/ask";

    private sealed class FakeRunner(Func<AgentRunRequest, CancellationToken, Task<AgentRunResult>> run) : IAgentRunner
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return run(request, ct);
        }
    }

    private static AgentRunResult Ok(object answer, int turns = 3, long tokens = 5000) => new(
        true, JsonSerializer.Serialize(answer), null, turns, new TokenUsage(tokens, 100, 0, 0), TimeSpan.FromSeconds(2), "sonnet", null);

    private static AgentRunResult Fail(string error, AgentFailureKind? kind = null) => new(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, "sonnet", error, Kind: kind);

    private static KbAsk AskOver(FakeRunner runner) => new(runner, new McpServerSpec("autopilot", ["mcp", "kb"]));

    private static void Write(UiFixture ui, string rel, string text)
    {
        var path = Path.Combine(ui.RepoFolder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static UiFixture Fixture(FakeRunner runner) => new(kbAsk: _ => AskOver(runner));

    private static void Seed(UiFixture ui)
    {
        Write(ui, "docs/knowledge/gate.md", "---\ntitle: The gate\nkind: feature\n---\nThe gate builds on a clean checkout.\n");
        Write(ui, "docs/adr/0012-clean-checkout.md", "# 0012. Build the gate on a clean checkout\n\nStatus: accepted\n");
    }

    private static string[] Files(string root) => [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar)).Select(f => Path.GetRelativePath(root, f)).Order()];

    [Fact]
    public async Task A_question_starts_one_run_with_the_request_of_the_ask_box_and_returns_the_answer_with_checked_sources()
    {
        var runner = new FakeRunner((_, _) => Task.FromResult(Ok(new
        {
            state = "answered",
            answer = "It builds in a fresh copy [1], see the record [2].",
            sources = new[] { "docs/knowledge/gate.md", "docs/adr/0012-clean-checkout.md" },
        })));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();
        Seed(ui);

        var (status, body) = await ui.PostAsync(Url, new { question = "Why does the gate build on a clean checkout?" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("answered", body.GetProperty("state").GetString());
        Assert.Contains("fresh copy", body.GetProperty("answer").GetString());
        var sources = body.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(["docs/knowledge/gate.md", "docs/adr/0012-clean-checkout.md"], sources.Select(s => s.GetProperty("path").GetString()));
        Assert.Equal(["The gate", "0012. Build the gate on a clean checkout"], sources.Select(s => s.GetProperty("title").GetString()));
        Assert.Equal(["feature", "adr"], sources.Select(s => s.GetProperty("kind").GetString()));
        Assert.True(body.GetProperty("seconds").GetInt32() >= 0);

        var request = Assert.Single(runner.Requests);
        Assert.Equal("sonnet", request.Model);
        Assert.Equal(["mcp__kb__kb_search", "mcp__kb__kb_read"], request.RoleConfig.AllowedTools);
        Assert.Empty(request.WritablePaths);
        Assert.Equal(20, request.RoleConfig.MaxToolCalls);
        Assert.Contains("Why does the gate build on a clean checkout?", request.Prompt);
        Assert.False(Directory.Exists(request.RunDirectory), "the run's own folder is removed afterwards");
    }

    [Fact]
    public async Task A_cited_path_that_is_not_an_entry_or_a_decision_record_is_dropped_and_titles_come_from_the_scanner()
    {
        var runner = new FakeRunner((_, _) => Task.FromResult(Ok(new
        {
            state = "answered",
            answer = "Answer [1][2][3][4].",
            sources = new[]
            {
                "docs/knowledge/made-up.md",          // does not exist
                "docs/knowledge/gate.md",
                "src/Program.cs",                     // exists but is not an entry
                "../outside.md",                      // escapes the project
                "docs/knowledge/gate.md",             // twice
                "docs/adr/0012-clean-checkout.md",
            },
        })));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();
        Seed(ui);
        Write(ui, "src/Program.cs", "class P {}");

        var (status, body) = await ui.PostAsync(Url, new { question = "gate?" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["docs/knowledge/gate.md", "docs/adr/0012-clean-checkout.md"],
            body.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task When_the_agent_finds_nothing_the_state_is_no_answer_with_no_sources()
    {
        var runner = new FakeRunner((_, _) => Task.FromResult(Ok(new { state = "no-answer", answer = "", sources = new[] { "docs/knowledge/gate.md" } })));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();
        Seed(ui);

        var (status, body) = await ui.PostAsync(Url, new { question = "How are release notes written?" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("no-answer", body.GetProperty("state").GetString());
        Assert.Empty(body.GetProperty("sources").EnumerateArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task An_empty_question_is_a_400_and_no_run_starts(string? question)
    {
        var runner = new FakeRunner((_, _) => throw new InvalidOperationException("must not run"));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();

        var (status, body) = await ui.PostAsync(Url, new { question });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_question_over_500_characters_is_a_400_and_500_is_accepted()
    {
        var runner = new FakeRunner((_, _) => Task.FromResult(Ok(new { state = "no-answer", answer = "", sources = Array.Empty<string>() })));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();

        var (tooLong, body) = await ui.PostAsync(Url, new { question = new string('x', 501) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong);
        Assert.Contains("500", body.GetProperty("error").GetString());
        Assert.Empty(runner.Requests);

        var (exact, _) = await ui.PostAsync(Url, new { question = new string('x', 500) });
        Assert.Equal(HttpStatusCode.OK, exact);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task A_failed_run_is_an_error_status_with_a_plain_message_and_never_a_half_answer()
    {
        var runner = new FakeRunner((_, _) => Task.FromResult(Fail("raw stderr", AgentFailureKind.Auth)));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();

        var (status, body) = await ui.PostAsync(Url, new { question = "gate?" });

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("Claude Code is not signed in on this computer.", body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("answer", out _));
    }

    [Fact]
    public async Task A_run_over_the_token_limit_or_with_an_unreadable_answer_is_an_error()
    {
        var calls = 0;
        var runner = new FakeRunner((_, _) => Task.FromResult(++calls == 1
            ? Ok(new { state = "answered", answer = "x", sources = Array.Empty<string>() }, tokens: 60_001)
            : new AgentRunResult(true, "not json", null, 2, TokenUsage.Zero, TimeSpan.Zero, "sonnet", null)));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();

        var (first, firstBody) = await ui.PostAsync(Url, new { question = "gate?" });
        var (second, _) = await ui.PostAsync(Url, new { question = "gate?" });

        Assert.Equal(HttpStatusCode.BadGateway, first);
        Assert.Contains("60,000", firstBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadGateway, second);
    }

    [Fact]
    public async Task A_build_without_the_ask_run_says_so_with_503()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.PostAsync(Url, new { question = "gate?" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("not available", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Cancelling_the_request_cancels_the_run_through_the_token_of_the_request()
    {
        var started = new TaskCompletionSource();
        var seen = new TaskCompletionSource<bool>();
        var runner = new FakeRunner(async (_, ct) =>
        {
            started.SetResult();
            // pause-allowed: fake agent that works until it is cancelled
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { seen.SetResult(true); throw; }
            return Fail("unreachable");
        });
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();
        using var abort = new CancellationTokenSource();

        var send = Task.Run(async () =>
        {
            try { await ui.Client.SendAsync(ui.Request(HttpMethod.Post, Url, new { question = "gate?" }), abort.Token); }
            catch (OperationCanceledException) { /* the browser went away */ }
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        abort.Cancel();

        Assert.True(await seen.Task.WaitAsync(TimeSpan.FromSeconds(20)), "the run saw its token cancelled");
        await send;
    }

    [Fact]
    public async Task Asking_writes_nothing_no_proposal_no_file_in_the_repository_and_no_new_file_in_the_workspace()
    {
        var runner = new FakeRunner((_, _) => Task.FromResult(Ok(new { state = "answered", answer = "A [1].", sources = new[] { "docs/knowledge/gate.md" } })));
        await using var ui = Fixture(runner);
        await ui.CreateProjectAsync();
        Seed(ui);
        // Other reads open the workspace files first, so what is compared is only what the question itself adds.
        await ui.GetAsync("/api/projects/demo/kb/proposals");
        var store = new KbProposalStore(ui.Workspace, "demo");
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ui.Workspace, "demo");
        var proposalsBefore = store.List();
        var tasksBefore = tasks.List(includeClosed: true).Count;
        var repoBefore = Files(ui.RepoFolder);
        var workspaceBefore = Files(ui.Workspace.Root);
        var contentBefore = File.ReadAllText(Path.Combine(ui.RepoFolder, "docs/knowledge/gate.md"));

        var (status, _) = await ui.PostAsync(Url, new { question = "Why?" });
        var (failed, _) = await ui.PostAsync(Url, new { question = "" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.BadRequest, failed);
        Assert.Equal(proposalsBefore.Count, store.List().Count);
        Assert.Equal(repoBefore, Files(ui.RepoFolder));
        Assert.Equal(contentBefore, File.ReadAllText(Path.Combine(ui.RepoFolder, "docs/knowledge/gate.md")));
        Assert.Equal(workspaceBefore, Files(ui.Workspace.Root));
        Assert.Equal(tasksBefore, tasks.List(includeClosed: true).Count);
    }
}
