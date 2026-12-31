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

        public List<IReadOnlyDictionary<string, string?>?> GitEnvironments { get; } = [];

        public string LsRemote { get; set; } = string.Empty;

        public bool Ancestor { get; set; } = true;

        public string PrList { get; set; } = "[]";

        public string OpenPrs { get; set; } = "[]";

        public int PrListExit { get; set; }

        public int CloseExit { get; set; }

        public int PushExit { get; set; }

        public int CreateExit { get; set; }

        public string Log { get; set; } = "fix(api): return 404\n";

        public int MergeExit { get; set; }

        public int DisableExit { get; set; }

        public string MergeError { get; set; } = "Pull request is not mergeable";

        public bool MergeTimesOut { get; set; }

        public Task<ProcessResult> Run(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
        {
            var list = args.ToArray();
            Calls.Add((file, list));
            if (file == "git")
            {
                GitEnvironments.Add(env);
            }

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
                "rev-parse --verify" => Ok("9f3c0de1\n"),
                "branch -m" => Ok(string.Empty),
                "push --no-verify" => PushExit == 0 ? Ok(string.Empty) : Fail(PushExit, "remote: Permission denied"),
                "pr list" => list.Contains("--head") ? (PrListExit == 0 ? Ok(PrList) : Fail(PrListExit, "gh unavailable")) : Ok(OpenPrs),
                "pr close" => CloseExit == 0 ? Ok(string.Empty) : Fail(CloseExit, "GraphQL: cannot close"),
                "pr edit" => Ok(string.Empty),
                "log --format=%B" => Ok(Log),
                "pr ready" => Ok(string.Empty),
                "pr merge" when list.Contains("--disable-auto") => DisableExit == 0 ? Ok(string.Empty) : Fail(DisableExit, "cannot disable"),
                "pr merge" when MergeTimesOut => new ProcessResult(-1, string.Empty, string.Empty, string.Empty, true, TimeSpan.Zero),
                "pr merge" => MergeExit == 0 ? Ok(string.Empty) : Fail(MergeExit, MergeError),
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
        var evidence = new Evidence("42", triage, new SelfReview("Return NotFound.", ["ProductsTests.Unknown_id_returns_404"], []), new ReviewResult(ReviewVerdict.Approve, [], Win: new ChangeRating("high", "Runs on every request."), ShippingRisk: new ChangeRating("low", "Small and covered.")));
        return new PublishRequest(item, branch, "diff --git a/x b/x", new GateDecision(outcome, []), evidence, Title: title, ChangedPaths: ["x"], HeadCommit: "9f3c0de1");
    }

    private static GitHubPublisher Publisher(FakeRun run, bool draft = true, Func<string, string?>? externalId = null) =>
        new("C:/work/shop", "origin", "main", "autopilot/", draft, externalId, run.Run);

    private static GitHubPublisher AutoMergePublisher(FakeRun run, IReadOnlyList<string>? risk = null, IReadOnlyList<string>? leak = null, bool pending = false, bool on = true) =>
        new("C:/work/shop", "origin", "main", "autopilot/", true, null, run.Run, new AutoMergeOptions(on, risk ?? [], leak ?? [], _ => pending));

    private static PublishRequest RequestWithDiff(string diff, params string[] paths) => Request() with { Diff = diff, ChangedPaths = paths.Length == 0 ? ["src/Api/Products.cs"] : paths };

    private const string CleanDiff = "diff --git a/src/Api/Products.cs b/src/Api/Products.cs\n--- a/src/Api/Products.cs\n+++ b/src/Api/Products.cs\n+return NotFound();";

    // ADR 0325: built at run time so no secret scanner reads a fake token in this file.
    private static string FakeToken => "ghp_" + new string('a', 36);

    private static PublishRequest WithBody(string body, string? title = "#42 fix(api): return 404") =>
        Request(title: title) with { WorkItem = new WorkItem("42", "Return 404 for unknown products", body, ["autopilot"], null) };

    private static void AssertNothingSent(FakeRun run) =>
        Assert.DoesNotContain(run.Calls, c => c.File == "git" && c.Args[0] == "push" || c.File == "gh" && c.Args[1] is "create" or "edit" or "comment");

    [Theory]
    [InlineData("pull request body", false)]
    [InlineData("pull request title", true)]
    public async Task A_token_of_a_known_form_never_reaches_the_arguments_or_the_body_file_of_gh_and_nothing_is_pushed(string part, bool inTitle)
    {
        var run = new FakeRun();
        var request = inTitle ? WithBody("The endpoint returns 500.", $"fix {FakeToken}") : WithBody($"Copied from the log: {FakeToken}");

        var result = await Publisher(run).PublishAsync(request, default);

        Assert.False(result.Succeeded);
        Assert.True(result.Refused);
        Assert.Contains(part, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeToken, result.Error, StringComparison.Ordinal);
        AssertNothingSent(run);
        Assert.Null(run.BodyFile);
        Assert.DoesNotContain(run.Calls, c => c.Args.Any(a => a.Contains(FakeToken, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_stored_draft_with_a_secret_is_refused_before_the_push()
    {
        var run = new FakeRun();
        var item = new WorkItem("42", "Return 404", "text", [], null);

        var result = await Publisher(run).PublishDraftAsync(item, "autopilot/42", "title", $"# t\n\nkey = {FakeToken}", default);

        Assert.True(result.Refused);
        Assert.Contains("pull request body", result.Error, StringComparison.Ordinal);
        AssertNothingSent(run);
    }

    [Fact]
    public async Task Ordinary_text_a_file_finding_a_variable_name_and_a_placeholder_are_published_unchanged()
    {
        var run = new FakeRun();
        string[] lines =
        [
            "src/Auth/TokenService.cs:42: the finding says the check is missing",
            "PasswordHasher.cs:12",
            "cancellationToken: ct",
            "Password: required",
            "Password: **required**",
            "**Invalid token: rejected**",
            "Authorization: src/Api/AuthPolicies.cs:12",
            "Authorization: RequireAuthorization()",
            "token: request.Token!",
            "password: SHA256-hashed.",
            "(password: SHA256-hashed)",
            "token: HMAC-SHA256",
            "token: [REDACTED:token]",
            "https://[REDACTED:credentials]@build.example.com/path",
            "Adds a basic GitHubPublisherTests.cs case and a Basic PoolRunner.BuildStep.cs change",
            "A bearer src/Autopilot.Core/PullRequests/PublishedText.cs note",
            "Open https://github.com/acme/widgets and C:/work/shop/src/A.cs on host build-01.corp",
            "Could not load file or assembly 'Acme.Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089'",
            "Stored as password: SHA256-hashed",
        ];

        var result = await Publisher(run).PublishAsync(WithBody(string.Join("\n", lines)), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.Refused);
        foreach (var line in lines)
        {
            Assert.Contains(line, run.Body, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nabc")]
    [InlineData("clone https://user:hunter2x@example.com/repo.git")]
    [InlineData("redis://:S3cretpass@host:6379")]
    [InlineData("password = Hunter2hunter2")]
    [InlineData("**Password:** Hunter2hunter2")]
    [InlineData("**password**: Hunter2hunter2")]
    [InlineData("`password`: Hunter2hunter2")]
    [InlineData("password: **hunter2**")]
    [InlineData("password: Hunter2.hunter")]
    [InlineData("{\"apiKey\": \"abcd1234efgh5678\"}")]
    [InlineData("Authorization: Bearer abcdefghijklmnop1234")]
    [InlineData("Authorization: abcdefghijklmnop1234")]
    [InlineData("AKIAABCDEFGHIJKLMNOP")]
    public void The_check_refuses_a_secret_and_names_the_part_but_never_the_value(string text)
    {
        const string part = "pull request body";

        var reason = PublishedText.Refusal(part, text);

        Assert.NotNull(reason);
        Assert.Contains(part, reason, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<PublishedTextRefusedException>(() => PublishedText.Ensure(part, text));
    }

    [Fact]
    public async Task Auto_merge_off_runs_the_same_commands_as_before_and_never_readies_or_merges()
    {
        var run = new FakeRun();

        var result = await AutoMergePublisher(run, on: false).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.AutoMerge);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] is "ready" or "merge");
        Assert.DoesNotContain(run.Calls, c => c.File == "git" && c.Args[0] == "log");
        var same = new FakeRun();
        await Publisher(same).PublishAsync(RequestWithDiff(CleanDiff), default);
        Assert.Equal(same.Calls.Select(c => c.File + " " + c.Args[0]), run.Calls.Select(c => c.File + " " + c.Args[0]));
    }

    [Fact]
    public async Task Auto_merge_on_marks_a_clean_change_ready_and_sets_auto_merge_with_squash_and_delete_branch()
    {
        var run = new FakeRun();

        var result = await AutoMergePublisher(run, ["src/Security/**"], ["AKIA[0-9A-Z]{16}"]).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.AutoMerge!.On, result.AutoMerge.Reason);
        Assert.Equal(["pr", "ready", "https://github.com/acme/widgets/pull/7"], run.Gh("ready"));
        Assert.Equal(["pr", "merge", "https://github.com/acme/widgets/pull/7", "--auto", "--squash", "--delete-branch", "--match-head-commit", "9f3c0de1"], run.Gh("merge"));
        Assert.Equal("9f3c0de1", result.AutoMerge.JudgedCommit);
    }

    [Theory]
    [InlineData("Post \"https://api.github.com/graphql\": net/http: timeout awaiting response headers")]
    [InlineData("unknown flag: --match-head-commit")]
    [InlineData("Head ref must be a branch")]
    public async Task Another_failure_that_mentions_a_head_is_not_reported_as_a_moved_head(string error)
    {
        var run = new FakeRun { MergeExit = 1, MergeError = error };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.False(result.AutoMerge!.On);
        Assert.DoesNotContain("moved away", result.AutoMerge.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_switch_on_that_timed_out_is_stored_on_with_the_judged_commit_so_the_guard_watches_it()
    {
        var run = new FakeRun { MergeTimesOut = true };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.AutoMerge!.On);
        Assert.Equal("9f3c0de1", result.AutoMerge.JudgedCommit);
        Assert.Contains("did not answer in time", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.True(result.AutoMerge.Unconfirmed);
    }

    [Fact]
    public async Task A_write_goes_on_after_the_lock_file_is_released_and_parallel_writers_keep_every_decision()
    {
        var folder = Path.Combine(Path.GetTempPath(), "am-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            var store = new AutoMergeStore(folder);
            Task writer;
            // Another handle holds the lock file, as a second process would.
            using (new FileStream(Path.Combine(folder, AutoMergeStore.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                writer = Task.Run(() => store.Set("1", new AutoMergeDecision(true, "a", "c1")));
                await Task.Delay(300); // pause-allowed: gives the writer time to reach the lock; a writer not yet started would pass too
                Assert.False(writer.IsCompleted);
            }

            await writer.WaitAsync(TimeSpan.FromSeconds(10));
            Parallel.For(2, 40, i => new AutoMergeStore(folder).Set(i.ToString(System.Globalization.CultureInfo.InvariantCulture), new AutoMergeDecision(false, "b")));

            Assert.Equal(39, store.All().Count);
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task When_the_head_moved_away_from_the_judged_commit_auto_merge_is_not_on_and_the_reason_says_so()
    {
        var run = new FakeRun { MergeExit = 1, MergeError = "Head branch was modified. Review and try the merge again." };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains("moved away from the judged commit 9f3c0de1", result.AutoMerge.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_auto_merge_request_leaves_the_pull_request_and_says_why()
    {
        var run = new FakeRun { MergeExit = 1 };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains("Pull request is not mergeable", result.AutoMerge.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_whose_tests_did_not_run_gets_a_draft_and_no_auto_merge_although_it_is_on_and_the_risk_is_low()
    {
        // ADR 0336: the added tests are Python and the test command is .NET.
        var run = new FakeRun();
        var request = RequestWithDiff(CleanDiff) with
        {
            Decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [new GateFinding(MergeGate.TestsNotRunRule, "The added tests were not run.")] },
        };
        Assert.Equal("low", request.Evidence.Review!.ShippingRisk!.Level);

        var result = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains("The added tests were not run.", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.Contains("--draft", run.Gh("create"));
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && (c.Args[1] == "ready" || c.Args.Contains("--auto")));
    }

    [Fact]
    public async Task An_answered_security_task_gets_a_draft_and_no_auto_merge_although_it_is_on_and_the_risk_is_low()
    {
        // ADR 0307: the hold travels as a warning of the passed decision; the diff touches no risk path and has no leak.
        var run = new FakeRun();
        var request = RequestWithDiff(CleanDiff) with
        {
            Decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [new GateFinding("security.answered-hold", "A security task a person answered.")] },
        };
        Assert.Equal("low", request.Evidence.Review!.ShippingRisk!.Level);

        var result = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains("A security task a person answered.", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.Contains("--draft", run.Gh("create"));
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && (c.Args[1] == "ready" || c.Args.Contains("--auto")));
    }

    [Theory]
    [InlineData("src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs")]
    [InlineData("src/Autopilot.Core/PullRequests/AutoMerge.cs")]
    [InlineData("src/Autopilot.Core/PullRequests/GitHubPublisher.cs")]
    [InlineData("src/Autopilot.Core/Gate/MergeGate.cs")]
    [InlineData("src/Autopilot.Core/Facts/GateFactsCollector.cs")]
    [InlineData("src/Autopilot.Core/Paths/GlobMatcher.cs")]
    public async Task A_change_to_the_code_that_enforces_the_safety_rules_is_not_auto_merged_although_the_risk_is_low(string path)
    {
        // ADR 0335: the project lists no risk path, so only the built-in list can hold the change.
        var run = new FakeRun();
        var request = RequestWithDiff($"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-old\n+new\n", path);
        Assert.Equal("low", request.Evidence.Review!.ShippingRisk!.Level);

        var result = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains(path, result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.Contains("--draft", run.Gh("create"));
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && (c.Args[1] == "ready" || c.Args.Contains("--auto")));
    }

    [Fact]
    public async Task A_change_the_gate_left_to_a_person_for_its_paths_is_not_auto_merged_whatever_its_path_list_says()
    {
        var run = new FakeRun();
        var request = RequestWithDiff(CleanDiff) with
        {
            Decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [new GateFinding("paths.needs-person", "Changed files that always need a person to review: CLAUDE.md.")] },
        };

        var result = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains("CLAUDE.md", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && (c.Args[1] == "ready" || c.Args.Contains("--auto")));
    }

    [Fact]
    public async Task The_paths_are_read_from_the_list_and_not_from_the_diff_text()
    {
        var run = new FakeRun();

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff, ".github/workflows/ci.yml"), default);

        Assert.False(result.AutoMerge!.On);
        Assert.Contains(".github/workflows/ci.yml", result.AutoMerge.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_whose_files_are_not_known_is_not_auto_merged()
    {
        var run = new FakeRun();

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff) with { ChangedPaths = null }, default);

        Assert.False(result.AutoMerge!.On);
        Assert.Contains("the list of changed files is not known", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && (c.Args[1] == "ready" || c.Args.Contains("--auto")));
    }

    [Theory]
    [InlineData("1a2b3c4d", "the gate judged commit 1a2b3c4d, but the pushed head is 9f3c0de1")]
    [InlineData(null, "the commit the gate judged is not known")]
    public async Task A_pushed_head_that_is_not_the_commit_the_gate_judged_is_published_but_not_auto_merged(string? judged, string reason)
    {
        var run = new FakeRun();

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff) with { HeadCommit = judged }, default);

        Assert.True(result.Succeeded);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains(reason, result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && (c.Args[1] == "ready" || c.Args.Contains("--auto")));
    }

    private const string PrWithAutoMerge = "[{\"number\":7,\"url\":\"https://github.com/acme/widgets/pull/7\",\"autoMergeRequest\":{\"enabledAt\":\"2026-12-28T10:00:00Z\"}}]";

    private static int IndexOf(FakeRun run, Func<(string File, string[] Args), bool> match) => run.Calls.FindIndex(c => match(c));

    [Fact]
    public async Task A_second_publish_rated_medium_switches_auto_merge_off_before_the_push_and_does_not_switch_it_on()
    {
        var run = new FakeRun();
        var first = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);
        Assert.True(first.AutoMerge!.On, first.AutoMerge.Reason);
        Assert.DoesNotContain(run.Calls, c => c.Args.Contains("--disable-auto"));

        run.Calls.Clear();
        run.PrList = PrWithAutoMerge;
        var request = RequestWithDiff(CleanDiff);
        request = request with { Evidence = request.Evidence with { Review = request.Evidence.Review! with { ShippingRisk = new ChangeRating("medium", "Touches the cache.") } } };

        var second = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(second.Succeeded, second.Error);
        Assert.False(second.AutoMerge!.On);
        Assert.Contains("medium", second.AutoMerge.Reason, StringComparison.Ordinal);
        var off = IndexOf(run, c => c.File == "gh" && c.Args.Contains("--disable-auto") && c.Args.Contains("7"));
        var push = IndexOf(run, c => c.File == "git" && c.Args[0] == "push");
        Assert.True(off >= 0 && push >= 0 && off < push);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args.Contains("--auto"));
    }

    [Fact]
    public async Task A_second_publish_rated_low_switches_auto_merge_off_before_the_push_and_on_again_after_it()
    {
        var run = new FakeRun { PrList = PrWithAutoMerge };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.AutoMerge!.On, result.AutoMerge.Reason);
        var off = IndexOf(run, c => c.File == "gh" && c.Args.Contains("--disable-auto"));
        var push = IndexOf(run, c => c.File == "git" && c.Args[0] == "push");
        var ready = IndexOf(run, c => c.File == "gh" && c.Args[1] == "ready");
        var on = IndexOf(run, c => c.File == "gh" && c.Args.Contains("--auto"));
        Assert.True(off >= 0 && off < push && push < ready && ready < on);
    }

    private static string Fork(int number, string extra = "\"autoMergeRequest\":null") =>
        $"{{\"number\":{number},\"url\":\"https://github.com/acme/widgets/pull/{number}\",\"isCrossRepository\":true,{extra}}}";

    [Fact]
    public async Task A_fork_pull_request_with_the_same_branch_name_is_never_edited_readied_or_given_auto_merge_and_does_not_hide_the_own_one()
    {
        var own = "{\"number\":9,\"url\":\"https://github.com/acme/widgets/pull/9\",\"isCrossRepository\":false,\"autoMergeRequest\":null}";
        var run = new FakeRun { PrList = $"[{Fork(3, "\"autoMergeRequest\":{}")},{Fork(4)},{Fork(5)},{own}]" };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("https://github.com/acme/widgets/pull/9", result.Location);
        Assert.Equal("9", run.Gh("edit")[2]);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args.Contains("--disable-auto"));
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] is "create" or "close");
        Assert.All(run.Calls.Where(c => c.File == "gh" && c.Args[1] == "list"), c => Assert.Contains("number,url,autoMergeRequest,isCrossRepository", c.Args));
    }

    [Fact]
    public async Task A_fork_pull_request_is_not_closed_as_superseded()
    {
        var run = new FakeRun { OpenPrs = "[{\"number\":3,\"headRefName\":\"autopilot/42-attempt-1\",\"isCrossRepository\":true}]" };

        var result = await Publisher(run).PublishAsync(Request("autopilot/42"), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] == "close");
    }

    [Fact]
    public async Task Every_open_pull_request_of_the_branch_with_auto_merge_on_is_switched_off_before_the_push_also_when_the_setting_is_off()
    {
        var run = new FakeRun
        {
            PrList = "[{\"number\":7,\"url\":\"https://github.com/acme/widgets/pull/7\",\"autoMergeRequest\":{}},{\"number\":8,\"url\":\"https://github.com/acme/widgets/pull/8\",\"autoMergeRequest\":{}}]",
        };

        var result = await AutoMergePublisher(run, on: false).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.AutoMerge);
        var push = IndexOf(run, c => c.File == "git" && c.Args[0] == "push");
        foreach (var n in new[] { "7", "8" })
        {
            var off = IndexOf(run, c => c.File == "gh" && c.Args.Contains("--disable-auto") && c.Args.Contains(n));
            Assert.True(off >= 0 && off < push, n);
        }

        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args.Contains("--auto"));
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] == "ready");
    }

    [Fact]
    public async Task A_failed_lookup_of_the_pull_request_stops_the_publish_before_the_push()
    {
        var run = new FakeRun { PrListExit = 1 };

        var result = await Publisher(run).PublishAsync(Request(), default);

        Assert.False(result.Succeeded);
        Assert.Contains("not known whether auto-merge is on", result.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "git" && c.Args[0] == "push");
    }

    [Theory]
    [InlineData(1, "[]")]
    [InlineData(0, "not json")]
    [InlineData(0, "")]
    [InlineData(0, "{}")]
    [InlineData(0, "[{\"number\":7,\"url\":\"u\"}]")]
    [InlineData(0, "[{\"number\":7,\"autoMergeRequest\":\"yes\"}]")]
    [InlineData(0, "[{\"number\":\"x\",\"autoMergeRequest\":{}}]")]
    [InlineData(0, "[{\"autoMergeRequest\":{}}]")]
    public async Task When_auto_merge_cannot_be_switched_off_or_its_state_is_unknown_nothing_is_pushed(int disableExit, string prList)
    {
        var run = new FakeRun { DisableExit = disableExit, PrList = disableExit == 0 ? prList : PrWithAutoMerge };

        var result = await AutoMergePublisher(run).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.False(result.Succeeded);
        Assert.Contains(disableExit == 0 ? "not known whether auto-merge is on" : "could not be switched off", result.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "git" && c.Args[0] == "push");
    }

    [Theory]
    [InlineData("medium", "not auto-merged: the reviewer rates the shipping risk medium")]
    [InlineData("high", "not auto-merged: the reviewer rates the shipping risk high")]
    [InlineData(null, "not auto-merged: the reviewer gave no shipping-risk rating")]
    public async Task A_change_not_rated_low_shipping_risk_is_not_auto_merged_and_the_reason_says_so(string? level, string reason)
    {
        var run = new FakeRun();
        var request = RequestWithDiff(CleanDiff);
        request = request with { Evidence = request.Evidence with { Review = request.Evidence.Review! with { ShippingRisk = level is null ? null : new ChangeRating(level, "Touches the cache.") } } };

        var result = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.StartsWith(reason, result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] is "ready" or "merge");
    }

    [Fact]
    public async Task The_pull_request_body_shows_win_and_shipping_risk_each_with_its_reason()
    {
        var run = new FakeRun();

        await Publisher(run).PublishAsync(Request(), default);

        Assert.Contains("Win: high. Runs on every request.", run.Body, StringComparison.Ordinal);
        Assert.Contains("Shipping risk: low. Small and covered.", run.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_opinion_that_did_not_run_is_in_the_body_and_holds_auto_merge_with_its_reason()
    {
        var run = new FakeRun();
        var request = RequestWithDiff(CleanDiff);
        request = request with { Evidence = request.Evidence with { SecondOpinionNotRun = new SecondOpinionNotRun("other-model", "model unavailable") } };

        var result = await AutoMergePublisher(run).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(result.AutoMerge!.On);
        Assert.Contains("Second opinion: not run: model unavailable", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] is "ready" or "merge");
        Assert.Contains("Second opinion: not run: model unavailable", Publisher(run).Body(request, "acme/widgets"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_risk_path_or_a_held_assertion_change_blocks_auto_merge_with_the_reason()
    {
        var risk = new FakeRun();
        var diff = CleanDiff + "\ndiff --git a/src/Security/Token.cs b/src/Security/Token.cs\n--- a/src/Security/Token.cs\n+++ b/src/Security/Token.cs\n+x";
        var riskResult = await AutoMergePublisher(risk, ["src/Security/**"]).PublishAsync(RequestWithDiff(diff, "src/Api/Products.cs", "src/Security/Token.cs"), default);

        Assert.False(riskResult.AutoMerge!.On);
        Assert.Contains("src/Security/Token.cs", riskResult.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.Contains(risk.Calls, c => c.File == "gh" && c.Args[1] == "create" && c.Args.Contains("--draft"));
        Assert.DoesNotContain(risk.Calls, c => c.File == "gh" && c.Args[1] is "ready" or "merge");

        var held = new FakeRun();
        var heldResult = await AutoMergePublisher(held, pending: true).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.False(heldResult.AutoMerge!.On);
        Assert.Contains("assertions", heldResult.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(held.Calls, c => c.File == "gh" && c.Args[1] is "ready" or "merge");
    }

    [Theory]
    [InlineData("SECRET-[a-z]{8}", "+token SECRET-abcdefgh", "ordinary", "fix", "the diff")]
    [InlineData("waiting for a person", "+x", "ordinary", "fix", "the pull request body")]
    [InlineData("SECRET-[a-z]{8}", "+x", "ordinary", "fix SECRET-abcdefgh", "the commit messages")]
    public async Task A_leak_pattern_match_in_the_diff_body_or_commits_blocks_auto_merge_and_hides_the_value(string pattern, string added, string _, string commit, string place)
    {
        var run = new FakeRun { Log = commit };

        var result = await AutoMergePublisher(run, leak: [pattern]).PublishAsync(RequestWithDiff(CleanDiff + "\n" + added), default);

        Assert.False(result.AutoMerge!.On);
        Assert.Contains(pattern, result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.Contains(place, result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefgh", result.AutoMerge.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] is "ready" or "merge");
    }

    [Fact]
    public async Task A_leak_pattern_that_matches_nowhere_leaves_auto_merge_on()
    {
        var run = new FakeRun();

        var result = await AutoMergePublisher(run, leak: ["SECRET-[a-z]{8}"]).PublishAsync(RequestWithDiff(CleanDiff), default);

        Assert.True(result.AutoMerge!.On, result.AutoMerge.Reason);
    }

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

        // Every git call of the publisher runs with hooks and core.fsmonitor off (ADR 0327): --no-verify does not stop reference-transaction.
        Assert.NotEmpty(run.GitEnvironments);
        Assert.All(run.GitEnvironments, env =>
        {
            var settings = Enumerable.Range(0, int.Parse(env!["GIT_CONFIG_COUNT"]!)).ToDictionary(i => env["GIT_CONFIG_KEY_" + i]!, i => env["GIT_CONFIG_VALUE_" + i]);
            Assert.Equal("false", settings["core.fsmonitor"]);
            Assert.True(Directory.Exists(settings["core.hooksPath"]) && !Directory.EnumerateFileSystemEntries(settings["core.hooksPath"]!).Any());
        });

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
        var run = new FakeRun { PrList = "[{\"number\":5,\"url\":\"https://github.com/acme/widgets/pull/5\",\"autoMergeRequest\":null}]" };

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
        var update = new FakeRun { PrList = "[{\"number\":5,\"url\":\"https://github.com/acme/widgets/pull/5\",\"autoMergeRequest\":null}]", OpenPrs = Open((3, "autopilot/42-attempt-1")) };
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
        Assert.DoesNotContain(run.Calls, c => c.File == "gh" && c.Args[1] is "create" or "edit" or "ready" or "merge");
    }

    // ADR 0269: the commit the pool pushes is recorded as its own; a failed push records nothing.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task The_pushed_commit_of_the_task_branch_is_recorded_only_when_the_push_worked(int pushExit, bool recorded)
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var pushed = new Autopilot.Core.Pool.PushedHeadStore(new Autopilot.Core.Workspace.Workspace(folder), "shop");
            var run = new FakeRun { PushExit = pushExit };

            await new GitHubPublisher("C:/work/shop", "origin", "main", "autopilot/", true, null, run.Run, pushed: pushed).PublishAsync(Request(), default);

            Assert.Equal(recorded, pushed.WasPushed("42", "autopilot/42", "9f3c0de1"));
            Assert.False(pushed.WasPushed("42", "autopilot/42", "a-person-commit"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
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
