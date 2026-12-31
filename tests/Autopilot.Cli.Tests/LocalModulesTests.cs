using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;

namespace Autopilot.Cli.Tests;

public sealed class LocalWorkItemSourceTests
{
    [Fact]
    public void Parse_reads_id_title_labels_and_body()
    {
        var (item, closed) = LocalWorkItemSource.Parse("001-fix-404.md", """
            # Fix 404 for missing book

            Labels: bug, api
            GET /books/9 returns 500.

            It should return 404.
            """);

        Assert.False(closed);
        Assert.Equal("001", item.Id);
        Assert.Equal("Fix 404 for missing book", item.Title);
        Assert.Equal(["bug", "api"], item.Labels);
        Assert.Equal("GET /books/9 returns 500.\n\nIt should return 404.", item.Body);
    }

    [Theory]
    [InlineData("Status: done", true)]
    [InlineData("status: Closed", true)]
    [InlineData("Status: open", false)]
    public void Parse_reads_status(string statusLine, bool expectedClosed)
    {
        var (item, closed) = LocalWorkItemSource.Parse("7.md", $"# T\n{statusLine}\nbody");
        Assert.Equal(expectedClosed, closed);
        Assert.Equal("7", item.Id);
        Assert.Equal("body", item.Body);
    }

    [Fact]
    public async Task ListOpen_skips_closed_files_and_Get_finds_any()
    {
        using var temp = new TempFolder();
        temp.Write(".autopilot/tasks/002-second.md", "# Second\nbody two");
        temp.Write(".autopilot/tasks/001-first.md", "# First\nbody one");
        temp.Write(".autopilot/tasks/003-done.md", "# Done\nStatus: done\n");
        temp.Write(".autopilot/tasks/notes.txt", "ignored");
        var source = new LocalWorkItemSource(temp.Path);

        var open = await source.ListOpenAsync(CancellationToken.None);
        var done = await source.GetAsync("003", CancellationToken.None);
        var missing = await source.GetAsync("999", CancellationToken.None);

        Assert.Equal(["001", "002"], open.Select(i => i.Id));
        Assert.Equal("Done", done?.Title);
        Assert.Null(missing);
    }

    [Fact]
    public async Task ListOpen_without_tasks_folder_is_empty()
    {
        using var temp = new TempFolder();
        Assert.Empty(await new LocalWorkItemSource(temp.Path).ListOpenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RecordTriage_writes_json_and_markdown_that_the_store_reads_back()
    {
        using var temp = new TempFolder();
        temp.Write(".autopilot/tasks/001-fix.md", "# Fix it\nbody");
        var source = new LocalWorkItemSource(temp.Path);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear bug.", ["returns 404"], RiskLevel.Low);

        await source.RecordTriageAsync("001", triage, CancellationToken.None);

        var json = File.ReadAllText(temp.Combine(".autopilot", "out", "triage", "001.json"));
        var markdown = File.ReadAllText(temp.Combine(".autopilot", "out", "triage", "001.md"));
        Assert.Contains("\"agent-ready\"", json);
        Assert.Contains("Label: **agent-ready**", markdown);
        Assert.Contains("- returns 404", markdown);

        var loaded = await new TriageStore(temp.Path).LoadAsync("001", CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal(TriageLabel.AgentReady, loaded.Label);
        Assert.Equal(["returns 404"], loaded.AcceptanceCriteria);
        Assert.Equal(RiskLevel.Low, loaded.Risk);
    }
}

public sealed class LocalPublisherTests
{
    [Fact]
    public async Task The_modules_store_the_auto_merge_decision_of_the_final_github_result_for_a_clean_and_a_blocked_change()
    {
        using var temp = new TempFolder();
        var workspace = new Autopilot.Core.Workspace.Workspace(temp.Combine("ws"));
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(workspace, "demo");
        var clean = tasks.Add("Clean change");
        var risky = tasks.Add("Risky change");
        Task<Autopilot.Core.Process.ProcessResult> Gh(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
        {
            var list = args.ToArray();
            var output = string.Join(' ', list.Take(2)) switch
            {
                "remote get-url" => "https://github.com/acme/widgets.git\n",
                "pr create" => "https://github.com/acme/widgets/pull/7\n",
                "pr list" => "[]",
                "rev-parse --verify" => "9f3c0de1\n",
                "log --format=%B" => "fix: a change\n",
                _ => string.Empty,
            };
            return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, output, string.Empty, output, false, TimeSpan.Zero));
        }

        var config = new Autopilot.Core.Config.AutopilotConfig
        {
            Modules = new Autopilot.Core.Config.ModulesConfig { Publisher = new Autopilot.Core.Config.ModuleConfig { Type = "github" } },
            Publisher = new Autopilot.Core.Config.PublisherConfig { AutoMerge = true },
            RiskPaths = ["src/Security/**"],
        };
        var (_, publisher) = Autopilot.Cli.ProjectServices.CreateModules(temp.Path, config, temp.Combine("data"), tasks, Gh);
        var decision = new GateDecision(GateOutcome.Passed, []);
        var evidence = new Evidence("1", new TriageResult(TriageLabel.AgentReady, "Clear.", ["ok"], RiskLevel.Low),
            new SelfReview("Done.", ["T.A"], []), new ReviewResult(ReviewVerdict.Approve, [], Win: new ChangeRating("high", "Hot path."), ShippingRisk: new ChangeRating("low", "Small.")));
        var mediumEvidence = evidence with { Review = evidence.Review! with { ShippingRisk = new ChangeRating("medium", "Needs a migration.") } };
        var medium = tasks.Add("Medium change");
        const string Safe = "diff --git a/src/Api/A.cs b/src/Api/A.cs\n+++ b/src/Api/A.cs\n+x";
        const string Risk = "diff --git a/src/Security/T.cs b/src/Security/T.cs\n+++ b/src/Security/T.cs\n+x";

        var first = await publisher.PublishAsync(new PublishRequest(new WorkItem(clean.Id, "Clean change", "b", []), "autopilot/" + clean.Id, Safe, decision, evidence, ChangedPaths: ["src/Api/A.cs"], HeadCommit: "9f3c0de1"), CancellationToken.None);
        var second = await publisher.PublishAsync(new PublishRequest(new WorkItem(risky.Id, "Risky change", "b", []), "autopilot/" + risky.Id, Risk, decision, evidence, ChangedPaths: ["src/Security/T.cs"], HeadCommit: "9f3c0de1"), CancellationToken.None);

        var third = await publisher.PublishAsync(new PublishRequest(new WorkItem(medium.Id, "Medium change", "b", []), "autopilot/" + medium.Id, Safe, decision, mediumEvidence, ChangedPaths: ["src/Api/A.cs"], HeadCommit: "9f3c0de1"), CancellationToken.None);

        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);
        Assert.True(third.Succeeded, third.Error);
        var ratings = new Autopilot.Core.PullRequests.ChangeRatingStore(workspace.ProjectFolder("demo")).Get(clean.Id);
        Assert.Equal("high", ratings!.Win!.Level);
        Assert.Equal("Small.", ratings.ShippingRisk!.Reason);
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(workspace.ProjectFolder("demo"));
        Assert.False(store.Get(medium.Id)!.On);
        Assert.Contains("shipping risk medium", store.Get(medium.Id)!.Reason, StringComparison.Ordinal);
        Assert.True(store.Get(clean.Id)!.On, store.Get(clean.Id)!.Reason);
        Assert.False(store.Get(risky.Id)!.On);
        Assert.Contains("src/Security/T.cs", store.Get(risky.Id)!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_task_history_of_the_modules_shows_a_refusal_of_the_remote_and_no_draft()
    {
        using var temp = new TempFolder();
        var workspace = new Autopilot.Core.Workspace.Workspace(temp.Combine("ws"));
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(workspace, "demo");
        var task = tasks.Add("Change");
        var calls = new List<string>();
        Task<Autopilot.Core.Process.ProcessResult> Gh(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
        {
            var list = args.ToArray();
            calls.Add(file + " " + string.Join(' ', list));
            var output = string.Join(' ', list.Take(2)) switch
            {
                "remote get-url" => "https://github.com/acme/widgets.git\n",
                "pr list" => "[]",
                _ => string.Empty,
            };
            return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, output, string.Empty, output, false, TimeSpan.Zero));
        }

        var config = new Autopilot.Core.Config.AutopilotConfig
        {
            Modules = new Autopilot.Core.Config.ModulesConfig { Publisher = new Autopilot.Core.Config.ModuleConfig { Type = "github" } },
        };
        var (_, publisher) = Autopilot.Cli.ProjectServices.CreateModules(temp.Path, config, temp.Combine("data"), tasks, Gh);
        var secret = "ghp_" + new string('a', 36);
        var evidence = new Evidence(task.Id, new TriageResult(TriageLabel.AgentReady, "Clear.", ["ok"], RiskLevel.Low),
            new SelfReview($"Done. Copied from the log: {secret}", ["T.A"], []), null);

        var result = await publisher.PublishAsync(
            new PublishRequest(new WorkItem(task.Id, "Change", "b", []), "autopilot/" + task.Id, "diff --git a/x b/x\n", new GateDecision(GateOutcome.Passed, []), evidence), CancellationToken.None);

        Assert.True(result.Refused);
        Assert.False(result.Succeeded);
        var history = tasks.Show(task.Number)!.History;
        var refusal = Assert.Single(history, h => h.Summary.Contains("refused", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("pull request body", refusal.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, refusal.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(history, h => h.Summary.StartsWith("Draft on branch", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.Contains("push", StringComparison.Ordinal) || c.Contains("pr create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publish_writes_the_bundle_and_returns_its_folder()
    {
        using var temp = new TempFolder();
        var item = new WorkItem("001", "Fix 404", "GET returns 500.", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["returns 404"], RiskLevel.Low);
        var evidence = new Evidence(
            "001",
            triage,
            new SelfReview("Return NotFound when the book is missing.", ["BooksTests.Missing_book_returns_404"], ["None really"]),
            new ReviewResult(ReviewVerdict.Approve, [], Win: new ChangeRating("medium", "Rare path."), ShippingRisk: new ChangeRating("low", "Tiny diff.")));
        var decision = new GateDecision(GateOutcome.Passed, []);

        var result = await new LocalPublisher(temp.Path).PublishAsync(
            new PublishRequest(item, "autopilot/001", "diff --git a/x b/x\n", decision, evidence), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(temp.Combine(".autopilot", "out", "runs", "001"), result.Location);
        Assert.Equal("diff --git a/x b/x\n", File.ReadAllText(Path.Combine(result.Location, "change.patch")));
        using var gate = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Location, "gate.json")));
        Assert.Equal("passed", gate.RootElement.GetProperty("outcome").GetString());
        using var evidenceJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Location, "evidence.json")));
        Assert.Equal("approve", evidenceJson.RootElement.GetProperty("review").GetProperty("verdict").GetString());

        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("# Fix 404", pr);
        Assert.Contains("Work item: 001", pr);
        Assert.Contains("Return NotFound when the book is missing.", pr);
        Assert.Contains("BooksTests.Missing_book_returns_404", pr);
        Assert.Contains("## Reviewer verdict", pr);
        Assert.Contains("approve", pr);
        Assert.Contains("- Win: medium. Rare path.", pr);
        Assert.Contains("- Shipping risk: low. Tiny diff.", pr);
        Assert.Contains("Passed.", pr);
        Assert.Contains("waiting for a person", pr);
    }

    [Fact]
    public async Task Publish_lists_gate_warnings_in_the_pull_request_text()
    {
        using var temp = new TempFolder();
        var item = new WorkItem("002", "Merge duplicates", "body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["x"], RiskLevel.Low);
        var evidence = new Evidence("002", triage, new SelfReview("s", [], []), new ReviewResult(ReviewVerdict.Approve, []));
        var decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [new GateFinding("tests.count", "Test count dropped 120 -> 105: removed Ns.A.One, Ns.A.Two")] };

        var result = await new LocalPublisher(temp.Path).PublishAsync(
            new PublishRequest(item, "autopilot/002", "diff", decision, evidence), CancellationToken.None);

        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("Passed.", pr);
        Assert.Contains("[tests.count] Test count dropped 120 -> 105: removed Ns.A.One, Ns.A.Two", pr);
    }
}
