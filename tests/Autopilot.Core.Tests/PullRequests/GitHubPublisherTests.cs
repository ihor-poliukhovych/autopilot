using Autopilot.Core.Gate;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Core.Tests.PullRequests;

/// <summary>The github publisher with a fake process runner: no git, no gh and no network.</summary>
public sealed class GitHubPublisherTests
{
    private const string Remote = "https://github.com/acme/widgets.git";

    private sealed class FakeRun
    {
        public List<(string File, string[] Args)> Calls { get; } = [];

        public string? BodyFile { get; private set; }

        public string? Body { get; private set; }

        public string RemoteUrl { get; set; } = Remote;

        public string LsRemote { get; set; } = string.Empty;

        public bool Ancestor { get; set; } = true;

        public string PrList { get; set; } = "[]";

        public string OpenPrs { get; set; } = "[]";

        public int CloseExit { get; set; }

        public int PushExit { get; set; }

        public int CreateExit { get; set; }

        public Task<ProcessResult> Run(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
        {
            var list = args.ToArray();
            Calls.Add((file, list));
            var key = string.Join(' ', list.Take(2));
            var bodyAt = Array.IndexOf(list, "--body-file");
            if (bodyAt >= 0)
            {
                BodyFile = list[bodyAt + 1];
                Body = File.ReadAllText(BodyFile);
            }

            return Task.FromResult(key switch
            {
                "remote get-url" => Ok(RemoteUrl + "\n"),
                "ls-remote --heads" => Ok(LsRemote),
                "cat-file -e" => Ok(string.Empty),
                "merge-base --is-ancestor" => Ancestor ? Ok(string.Empty) : Fail(1, string.Empty),
                "show-ref --verify" => Fail(1, string.Empty),
                "rev-parse --verify" => Ok(string.Empty),
                "branch -m" => Ok(string.Empty),
                "push --no-verify" => PushExit == 0 ? Ok(string.Empty) : Fail(PushExit, "remote: Permission denied"),
                "pr list" => Ok(list.Contains("--head") ? PrList : OpenPrs),
                "pr close" => CloseExit == 0 ? Ok(string.Empty) : Fail(CloseExit, "GraphQL: cannot close"),
                "pr edit" => Ok(string.Empty),
                "pr create" => CreateExit == 0 ? Ok("https://github.com/acme/widgets/pull/7\n") : Fail(CreateExit, "GraphQL: not allowed"),
                _ => Fail(99, "unexpected " + file + " " + string.Join(' ', list)),
            });
        }

        public string[] Gh(string verb) => Calls.Single(c => c.File == "gh" && c.Args[1] == verb).Args;

        private static ProcessResult Ok(string output) => new(0, output, string.Empty, output, false, TimeSpan.Zero);

        private static ProcessResult Fail(int code, string error) => new(code, string.Empty, error, error, false, TimeSpan.Zero);
    }

    private static PublishRequest Request(string branch = "autopilot/42", GateOutcome outcome = GateOutcome.Passed, string? title = "#42 fix(api): return 404", string? url = null)
    {
        var item = new WorkItem("42", "Return 404 for unknown products", "The endpoint returns 500.", ["autopilot"], url);
        var triage = new TriageResult(TriageLabel.AgentReady, "Small.", ["GET /products/999 returns 404"], RiskLevel.Low);
        var evidence = new Evidence("42", triage, new SelfReview("Return NotFound.", ["ProductsTests.Unknown_id_returns_404"], []), new ReviewResult(ReviewVerdict.Approve, []));
        return new PublishRequest(item, branch, "diff --git a/x b/x", new GateDecision(outcome, []), evidence, Title: title);
    }

    private static GitHubPublisher Publisher(FakeRun run, bool draft = true, Func<string, string?>? externalId = null) =>
        new("C:/work/shop", "origin", "main", "autopilot/", draft, externalId, run.Run);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pushes_the_branch_then_opens_a_pull_request_that_is_a_draft_as_set(bool draft)
    {
        var run = new FakeRun();

        var result = await Publisher(run, draft).PublishAsync(Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("https://github.com/acme/widgets/pull/7", result.Location);
        Assert.Null(result.BranchName);
        var push = run.Calls.Single(c => c.File == "git" && c.Args[0] == "push").Args;
        Assert.Equal(["push", "--no-verify", "--porcelain", "origin", "refs/heads/autopilot/42:refs/heads/autopilot/42"], push);
        Assert.DoesNotContain(run.Calls, c => c.Args.Contains("--force") || c.Args.Contains("-f") || c.Args.Contains("--force-with-lease"));

        var create = run.Gh("create");
        Assert.Equal(draft, create.Contains("--draft"));
        Assert.Equal("acme/widgets", create[Array.IndexOf(create, "--repo") + 1]);
        Assert.Equal("main", create[Array.IndexOf(create, "--base") + 1]);
        Assert.Equal("autopilot/42", create[Array.IndexOf(create, "--head") + 1]);
        Assert.Equal("#42 fix(api): return 404", create[Array.IndexOf(create, "--title") + 1]);
        Assert.False(File.Exists(run.BodyFile), "the temporary body file is removed");
    }

    [Fact]
    public async Task The_body_is_the_pull_request_text_without_the_title_line_and_the_patch_pointer()
    {
        var run = new FakeRun();

        await Publisher(run).PublishAsync(Request(), default);

        Assert.NotNull(run.Body);
        Assert.DoesNotContain("# Return 404", run.Body!.Split('\n')[0], StringComparison.Ordinal);
        Assert.Contains("waiting for a person", run.Body, StringComparison.Ordinal);
        Assert.Contains("ProductsTests.Unknown_id_returns_404", run.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("change.patch", run.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Closes", run.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_task_from_a_github_issue_of_the_same_repository_gets_closes_hash_n()
    {
        var run = new FakeRun();

        await Publisher(run, externalId: id => id == "42" ? "github:acme/widgets#17" : null).PublishAsync(Request(), default);

        Assert.StartsWith("Closes #17\n", run.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_of_another_repository_is_named_in_full_and_the_issue_link_is_a_fallback()
    {
        var run = new FakeRun();
        await Publisher(run, externalId: _ => "github:other/tracker#3").PublishAsync(Request(), default);
        Assert.StartsWith("Closes other/tracker#3\n", run.Body, StringComparison.Ordinal);

        var linked = new FakeRun();
        await Publisher(linked).PublishAsync(Request(url: "https://github.com/acme/widgets/issues/9"), default);
        Assert.StartsWith("Closes #9\n", linked.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_open_pull_request_of_the_branch_is_updated_not_opened_again()
    {
        var run = new FakeRun { PrList = "[{\"number\":5,\"url\":\"https://github.com/acme/widgets/pull/5\"}]" };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("https://github.com/acme/widgets/pull/5", result.Location);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] == "create");
        var edit = run.Gh("edit");
        Assert.Equal("5", edit[2]);
        Assert.Equal("#42 fix(api): return 404", edit[Array.IndexOf(edit, "--title") + 1]);
        Assert.NotNull(run.Body);
    }

    private static string Open(params (int Number, string Head)[] prs) =>
        "[" + string.Join(',', prs.Select(p => $"{{\"number\":{p.Number},\"url\":\"https://github.com/acme/widgets/pull/{p.Number}\",\"headRefName\":\"{p.Head}\"}}")) + "]";

    [Fact]
    public async Task A_new_pull_request_closes_the_other_open_ones_of_the_same_task_only()
    {
        var run = new FakeRun { OpenPrs = Open((3, "autopilot/42-attempt-1"), (4, "autopilot/42"), (5, "autopilot/420"), (6, "autopilot/420-attempt-1")) };

        var result = await Publisher(run).PublishAsync(Request("autopilot/42-attempt-2"), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.Error);
        var closes = run.Calls.Where(c => c.File == "gh" && c.Args[1] == "close").Select(c => c.Args).ToList();
        Assert.Equal(["3", "4"], closes.Select(c => c[2]).ToArray());
        Assert.All(closes, c => Assert.Contains("https://github.com/acme/widgets/pull/7", c[Array.IndexOf(c, "--comment") + 1], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_renamed_nested_attempt_branch_still_closes_every_pull_request_of_the_task()
    {
        var run = new FakeRun { OpenPrs = Open((3, "autopilot/42-attempt-1"), (4, "autopilot/42"), (5, "autopilot/420"), (6, "autopilot/42-attempt-1-attempt-1")) };

        var result = await Publisher(run).PublishAsync(Request("autopilot/42-attempt-1-attempt-2"), default);

        Assert.True(result.Succeeded, result.Error);
        var closes = run.Calls.Where(c => c.File == "gh" && c.Args[1] == "close").Select(c => c.Args[2]).ToArray();
        Assert.Equal(["3", "4", "6"], closes);
    }

    [Fact]
    public async Task Nothing_is_closed_on_an_update_or_when_the_task_has_no_other_pull_request()
    {
        var update = new FakeRun { PrList = "[{\"number\":5,\"url\":\"https://github.com/acme/widgets/pull/5\"}]", OpenPrs = Open((3, "autopilot/42-attempt-1")) };
        await Publisher(update).PublishAsync(Request(), default);
        Assert.DoesNotContain(update.Calls, c => c.File == "gh" && c.Args[1] == "close");

        var none = new FakeRun { OpenPrs = Open((5, "autopilot/11")) };
        await Publisher(none).PublishAsync(Request(), default);
        Assert.DoesNotContain(none.Calls, c => c.File == "gh" && c.Args[1] == "close");
    }

    [Fact]
    public async Task A_failed_close_names_the_step_and_says_the_new_pull_request_was_opened()
    {
        var run = new FakeRun { OpenPrs = Open((3, "autopilot/42-attempt-1")), CloseExit = 1 };

        var result = await Publisher(run).PublishAsync(Request("autopilot/42"), default);

        Assert.True(result.Succeeded);
        Assert.Equal("https://github.com/acme/widgets/pull/7", result.Location);
        Assert.Contains("gh pr close", result.Error, StringComparison.Ordinal);
        Assert.Contains("was opened", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_is_ready_approved_merged_or_set_to_auto_merge()
    {
        var run = new FakeRun();

        await Publisher(run).PublishAsync(Request(), default);

        var verbs = run.Calls.Where(c => c.File == "gh").Select(c => c.Args[1]).ToList();
        Assert.All(verbs, v => Assert.Contains(v, new[] { "list", "create", "edit" }));
        Assert.DoesNotContain(run.Calls, c => c.Args.Any(a => a is "--auto" or "--approve" or "ready" or "merge"));
    }

    [Fact]
    public async Task A_remote_branch_with_other_commits_is_not_forced_the_branch_is_renamed()
    {
        var run = new FakeRun { LsRemote = "abc123\trefs/heads/autopilot/42\n", Ancestor = false };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("autopilot/42-attempt-1", result.BranchName);
        Assert.Contains(run.Calls, c => c.File == "git" && c.Args.SequenceEqual(["branch", "-m", "autopilot/42", "autopilot/42-attempt-1"]));
        Assert.Contains("refs/heads/autopilot/42-attempt-1:refs/heads/autopilot/42-attempt-1", run.Calls.Single(c => c.Args[0] == "push").Args);
    }

    [Fact]
    public async Task A_remote_branch_that_is_an_ancestor_is_pushed_forward_under_the_same_name()
    {
        var run = new FakeRun { LsRemote = "abc123\trefs/heads/autopilot/42\n", Ancestor = true };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.BranchName);
        Assert.DoesNotContain(run.Calls, c => c.Args.Length > 1 && c.Args[0] == "branch");
    }

    [Fact]
    public async Task A_failed_push_reports_the_error_and_opens_no_pull_request()
    {
        var run = new FakeRun { PushExit = 1 };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.False(result.Succeeded);
        Assert.Contains("git push of 'autopilot/42' to 'origin' failed", result.Error, StringComparison.Ordinal);
        Assert.Contains("Permission denied", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh");
    }

    [Fact]
    public async Task A_failed_pull_request_says_the_branch_was_pushed()
    {
        var run = new FakeRun { CreateExit = 1 };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.False(result.Succeeded);
        Assert.Contains("was pushed, but gh could not open the pull request", result.Error, StringComparison.Ordinal);
        Assert.Contains("not allowed", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remote_that_is_not_on_github_stops_before_any_push()
    {
        var run = new FakeRun { RemoteUrl = "https://dev.azure.com/org/proj/_git/repo" };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.False(result.Succeeded);
        Assert.Contains("not a GitHub repository", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.Args[0] == "push");
    }

    [Fact]
    public async Task A_change_the_gate_did_not_pass_is_refused_without_any_command()
    {
        var run = new FakeRun();

        var result = await Publisher(run).PublishAsync(Request(outcome: GateOutcome.Rejected), default);

        Assert.False(result.Succeeded);
        Assert.Empty(run.Calls);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("autopilot/")]
    [InlineData("autopilot/a..b")]
    [InlineData("autopilot/a b")]
    public async Task Only_a_plain_agent_branch_can_be_pushed(string branch)
    {
        var run = new FakeRun();

        var result = await Publisher(run).PublishAsync(Request(branch), default);

        Assert.False(result.Succeeded);
        Assert.Empty(run.Calls);
    }
}
