using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Publish later (task 1134, ADR 0227): a local draft gets its branch pushed and one pull request, once.</summary>
public sealed class DraftPublishingTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly Ws _workspace;
    private readonly RunStore _runs;
    private readonly LocalTaskService _tasks;
    private readonly List<string> _calls = [];
    private bool _prExists;

    private const string LongTitle = "Pool drafts stay local on a GitHub project, with nothing saying so and no way to publish them later";

    public DraftPublishingTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        new ProjectRegistry(_workspace).Add(new NewProject("shop", _repo));
        _tasks = new LocalTaskService(_workspace, "shop");
        _runs = new RunStore(_workspace, "shop");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static ProcessResult Ok(string output = "") => new(0, output, string.Empty, output, false, TimeSpan.Zero);

    private Autopilot.Core.Intake.GhProcessRun Run() => (file, argList, _, _, _, _) =>
    {
        var args = argList.ToList();
        _calls.Add(file + " " + string.Join(' ', args));
        if (file == "git")
        {
            return Task.FromResult(args[0] switch
            {
                "remote" => Ok("https://github.com/acme/widgets.git"),
                "ls-remote" => Ok(string.Empty),
                _ => Ok(),
            });
        }

        if (args[0] == "pr" && args[1] == "list")
        {
            return Task.FromResult(Ok(_prExists ? "[{\"number\":7,\"url\":\"https://github.com/acme/widgets/pull/7\"}]" : "[]"));
        }

        _prExists = true;
        return Task.FromResult(Ok("https://github.com/acme/widgets/pull/7"));
    };

    private static AutopilotConfig Config(string publisher) => new() { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = publisher } } };

    private string LocalDraft(GateOutcome gate = GateOutcome.Passed)
    {
        var task = _tasks.Import(new TaskImport($"github:acme/widgets#{750 + _tasks.List(includeClosed: true).Count}",LongTitle, "text", ["bug"], false)).Task;
        var folder = ProjectPaths.RunFolder(_repo, task.Id, null);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "PULL_REQUEST.md"), $"# {LongTitle}\n\n- Work item: {task.Id}\n- Patch: `change.patch` in this folder\n\n## Summary\n\nDone.\n");
        _runs.Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", "autopilot/" + task.Id, folder, new GateDecision(gate, [])), DateTimeOffset.UtcNow);
        return task.Id;
    }

    [Fact]
    public async Task Publish_opens_one_pull_request_with_a_valid_title_and_a_second_call_changes_nothing()
    {
        var id = LocalDraft();
        var service = new DraftPublishing(_repo, null, Config("github"), _runs, _workspace, "shop", _tasks, Run());

        var first = await service.PublishAsync(id, default);
        var callsAfterFirst = _calls.Count;
        var second = await service.PublishAsync(id, default);

        Assert.Equal(DraftPublishStatus.Published, first.Status);
        Assert.Equal("https://github.com/acme/widgets/pull/7", _runs.List(id, 1)[0].PullRequest);
        Assert.Single(_calls, c => c.StartsWith("gh pr create", StringComparison.Ordinal));
        var create = _calls.Single(c => c.StartsWith("gh pr create", StringComparison.Ordinal));
        var title = create.Split(" --title ")[1].Split(" --body-file ")[0];
        Assert.InRange(title.Length, 1, DraftPublishing.MaxTitle);
        Assert.Matches(@"^[a-z]+(\([a-z0-9-]+\))?: \S", title);
        Assert.Equal(DraftPublishStatus.AlreadyPublished, second.Status);
        Assert.Equal(callsAfterFirst, _calls.Count);
        Assert.Empty(service.Waiting());
    }

    [Fact]
    public async Task A_draft_published_later_is_no_longer_shown_with_the_results_of_a_refused_run()
    {
        var id = LocalDraft();
        var folder = ProjectPaths.RunFolder(_repo, id, null);
        File.WriteAllText(Path.Combine(folder, "evidence.json"), "{\"acceptanceTestResults\":[{\"acceptanceTest\":\"a\",\"status\":\"passed\"}]}");
        AtResultReader.WriteRefused(folder, [new Autopilot.Core.AtResult("a", Autopilot.Core.AtStatus.Failed)], TimeProvider.System.GetUtcNow().AddMinutes(1));
        Assert.False(AtResultReader.ReadNewest(_repo, id, null)!.Published);

        var outcome = await new DraftPublishing(_repo, null, Config("github"), _runs, _workspace, "shop", _tasks, Run()).PublishAsync(id, default);

        Assert.Equal(DraftPublishStatus.Published, outcome.Status);
        Assert.True(AtResultReader.ReadNewest(_repo, id, null)!.Published);
    }

    [Fact]
    public async Task A_stored_draft_with_a_secret_is_refused_and_the_advice_names_the_saved_file_to_correct()
    {
        var id = LocalDraft();
        var path = Path.Combine(ProjectPaths.RunFolder(_repo, id, null), "PULL_REQUEST.md");
        var secret = "ghp_" + new string('f', 36);
        File.AppendAllText(path, $"\nCopied: {secret}\n");
        var service = new DraftPublishing(_repo, null, Config("github"), _runs, _workspace, "shop", _tasks, Run());

        var refused = await service.PublishAsync(id, default);

        Assert.Equal(DraftPublishStatus.Refused, refused.Status);
        Assert.Contains(path, refused.Message, StringComparison.Ordinal);
        Assert.Contains("pull request body", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_calls, c => c.StartsWith("git push", StringComparison.Ordinal) || c.StartsWith("gh pr create", StringComparison.Ordinal));

        File.WriteAllText(path, File.ReadAllText(path).Replace(secret, "[REDACTED:token]", StringComparison.Ordinal));
        Assert.Equal(DraftPublishStatus.Published, (await service.PublishAsync(id, default)).Status);
    }

    [Fact]
    public async Task Publish_refuses_a_local_publisher_and_a_task_without_a_passed_gate()
    {
        var id = LocalDraft();
        var rejected = LocalDraft(GateOutcome.Rejected);

        var local = await new DraftPublishing(_repo, null, Config("local"), _runs, _workspace, "shop", _tasks, Run()).PublishAsync(id, default);
        var github = new DraftPublishing(_repo, null, Config("github"), _runs, _workspace, "shop", _tasks, Run());
        var noGate = await github.PublishAsync(rejected, default);

        Assert.Equal(DraftPublishStatus.Refused, local.Status);
        Assert.Contains("local", local.Message, StringComparison.Ordinal);
        Assert.Equal(DraftPublishStatus.Refused, noGate.Status);
        Assert.Contains("no passed gate", noGate.Message, StringComparison.Ordinal);
        Assert.Empty(_calls);
        Assert.Equal([id], github.Waiting().Select(r => r.WorkItemId));

        // A task merged into the integration branch is no waiting draft and is not published on its own.
        var integrated = new DraftPublishing(_repo, null, Config("github"), _runs, _workspace, "shop", _tasks, Run(), new HashSet<string> { id });
        Assert.Empty(integrated.Waiting());
        var skipped = await integrated.PublishAsync(id, default);
        Assert.Equal(DraftPublishStatus.Refused, skipped.Status);
        Assert.Contains("integration branch", skipped.Message, StringComparison.Ordinal);
        Assert.Empty(_calls);
    }

    [Fact]
    public void The_title_is_cut_at_a_word_to_at_most_72_characters()
    {
        var item = new WorkItem("750", LongTitle, string.Empty, []);

        var title = DraftPublishing.Title(Config("github"), item);

        Assert.True(title.Length <= 72);
        Assert.DoesNotContain("\n", title, StringComparison.Ordinal);
        Assert.False(title.EndsWith(' '));
    }

    [Fact]
    public void A_local_publisher_warning_needs_intake_a_github_remote_and_the_local_type()
    {
        var intake = new AutopilotConfig { Intake = new IntakeConfig { Github = new GithubIntakeConfig { Enabled = true } } };
        var github = intake with { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "github" } } };

        Assert.NotNull(LocalPublisherWarning.For(intake, "origin", "https://github.com/acme/widgets.git"));
        Assert.Null(LocalPublisherWarning.For(intake, "origin", "https://dev.azure.com/o/p/_git/r"));
        Assert.Null(LocalPublisherWarning.For(github, "origin", "https://github.com/acme/widgets.git"));
        Assert.Null(LocalPublisherWarning.For(new AutopilotConfig(), "origin", "https://github.com/acme/widgets.git"));
    }
}
