using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Core.Tests.PullRequests;

/// <summary>Publishing the waiting local drafts of passed tasks (task 1134) with a fake git and gh: nothing is pushed.</summary>
public sealed class DraftPublishServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-draft-" + Guid.NewGuid().ToString("N"));

    private sealed class Items(params WorkItem[] items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeRun
    {
        public List<string[]> Calls { get; } = [];

        public bool BranchExists { get; set; } = true;

        public Task<ProcessResult> Run(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
        {
            var list = args.ToArray();
            Calls.Add([file, .. list]);
            var key = string.Join(' ', list.Take(2));
            return Task.FromResult(key switch
            {
                "remote get-url" => Ok("https://github.com/acme/widgets.git\n"),
                "rev-parse --verify" => BranchExists ? Ok(string.Empty) : Fail(1),
                "ls-remote --heads" or "push --no-verify" or "cat-file -e" => Ok(string.Empty),
                "pr list" => Ok("[]"),
                "pr create" => Ok("https://github.com/acme/widgets/pull/9\n"),
                _ => Fail(99),
            });
        }

        public int Creates => Calls.Count(c => c[0] == "gh" && c[2] == "create");

        private static ProcessResult Ok(string output) => new(0, output, string.Empty, output, false, TimeSpan.Zero);

        private static ProcessResult Fail(int code) => new(code, string.Empty, "no", "no", false, TimeSpan.Zero);
    }

    private static readonly WorkItem Item = new("7", "Pool drafts stay local on a GitHub project, with nothing saying so and no way to publish them later",
        "Body.", ["bug"], "https://github.com/acme/widgets/issues/750");

    private static AutopilotConfig Config(string publisher) => new() { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = publisher } } };

    private string Draft(bool gatePassed = true)
    {
        var folder = ProjectPaths.RunFolder(_root, "7");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "PULL_REQUEST.md"), "# " + Item.Title + "\n\n**Status: waiting for a person.**\n- Patch: `change.patch` in this folder\n\n## Summary\n\nDone.\n");
        File.WriteAllText(Path.Combine(folder, GateReport.FileName),
            "{\"outcome\":\"" + (gatePassed ? "Passed" : "Rejected") + "\",\"evidence\":{\"reviewVerdict\":\"approve\"}}");
        return folder;
    }

    private DraftPublishService Service(FakeRun run, string publisher = "github")
    {
        var config = Config(publisher);
        var github = new GitHubPublisher(_root, "origin", "main", "autopilot/", draft: true, run: run.Run);
        return new DraftPublishService(_root, null, config, github, new Items(Item), run.Run);
    }

    [Fact]
    public async Task A_passed_local_draft_gets_one_pull_request_with_a_valid_title_and_a_repeat_changes_nothing()
    {
        var run = new FakeRun();
        Draft();
        var service = Service(run);

        Assert.Equal(["7"], await service.WaitingAsync(default));
        var first = await service.PublishAsync("7", default);

        Assert.Equal(DraftPublishStatus.Published, first.Status);
        Assert.Equal("https://github.com/acme/widgets/pull/9", first.Url);
        Assert.Equal(1, run.Creates);
        var create = run.Calls.Single(c => c[0] == "gh" && c[2] == "create");
        var title = create[Array.IndexOf(create, "--title") + 1];
        Assert.Matches(DraftPublishService.TitleRule, title);
        Assert.True(title.Length <= 72, title);
        Assert.StartsWith("fix: ", title, StringComparison.Ordinal);
        Assert.Contains(run.Calls, c => c[0] == "git" && c[1] == "push");

        var calls = run.Calls.Count;
        var second = await service.PublishAsync("7", default);

        Assert.Equal(DraftPublishStatus.AlreadyPublished, second.Status);
        Assert.Equal(calls, run.Calls.Count);
        Assert.Equal(1, run.Creates);
        Assert.Empty(await service.WaitingAsync(default));
    }

    [Fact]
    public async Task The_body_carries_the_closes_line_of_a_task_from_a_github_issue()
    {
        var run = new FakeRun();
        Draft();
        string? body = null;
        Task<ProcessResult> Capture(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
        {
            var list = args.ToArray();
            if (Array.IndexOf(list, "--body-file") is var at and >= 0)
            {
                body = File.ReadAllText(list[at + 1]);
            }

            return run.Run(file, list, cwd, timeout, env, ct);
        }

        var github = new GitHubPublisher(_root, "origin", "main", "autopilot/", draft: true, run: Capture);
        var service = new DraftPublishService(_root, null, Config("github"), github, new Items(Item), Capture);

        Assert.Equal(DraftPublishStatus.Published, (await service.PublishAsync("7", default)).Status);
        Assert.StartsWith("Closes #750", body, StringComparison.Ordinal);
        Assert.Contains("## Summary", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_refuses_with_a_reason_and_changes_nothing()
    {
        var run = new FakeRun();
        Draft();

        var local = await Service(run, "local").PublishAsync("7", default);
        Assert.Equal(DraftPublishStatus.Refused, local.Status);
        Assert.Contains("\"local\"", local.Message, StringComparison.Ordinal);

        Draft(gatePassed: false);
        var rejected = await Service(run).PublishAsync("7", default);
        Assert.Equal(DraftPublishStatus.Refused, rejected.Status);
        Assert.Contains("no passed gate", rejected.Message, StringComparison.Ordinal);

        Draft();
        run.BranchExists = false;
        var gone = await Service(run).PublishAsync("7", default);
        Assert.Equal(DraftPublishStatus.Refused, gone.Status);
        Assert.Contains("no local branch", gone.Message, StringComparison.Ordinal);

        Assert.Equal(0, run.Creates);
        Assert.DoesNotContain(run.Calls, c => c[0] == "git" && c[1] == "push");
    }

    [Fact]
    public void A_title_the_rule_refuses_is_replaced_by_a_conventional_one_cut_at_a_word()
    {
        var config = Config("github") with { PrTitleTemplate = "[autopilot] {title}" };

        var title = DraftPublishService.Title(config, Item);

        Assert.Matches(DraftPublishService.TitleRule, title);
        Assert.True(title.Length <= 72, title);
        Assert.StartsWith("fix: pool drafts stay local", title, StringComparison.Ordinal);
        Assert.False(title.EndsWith(' ') || Item.Title.Contains(title[5..] + "x", StringComparison.Ordinal), "cut at a word, not inside one");
    }

    [Fact]
    public void The_warning_needs_the_intake_a_github_remote_and_the_local_publisher()
    {
        var intake = Config("local") with { Intake = new IntakeConfig { Github = new GithubIntakeConfig { Enabled = true } } };

        Assert.NotNull(LocalDraftAdvice.Warning(intake, "github"));
        Assert.Null(LocalDraftAdvice.Warning(intake, "azure-devops"));
        Assert.Null(LocalDraftAdvice.Warning(intake with { Modules = Config("github").Modules }, "github"));
        Assert.Null(LocalDraftAdvice.Warning(Config("local"), "github"));
        Assert.NotNull(LocalDraftAdvice.Warning(Config("local") with { Intake = new IntakeConfig { Github = new GithubIntakeConfig { CloseOnMerge = true } } }, "github"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp folder that stays is harmless.
        }
    }
}
