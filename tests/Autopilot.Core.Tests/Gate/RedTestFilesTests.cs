using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Repo = Autopilot.Core.Tests.Pipeline.GreenTestStepTests.Repo;

namespace Autopilot.Core.Tests.Gate;

public sealed class RedTestFilesTests
{
    private const string Red = "tests/NewTests.cs";

    private static readonly string[] TestPaths = ["tests/**"];

    private static async Task<string> CommitAsync(Repo repo)
    {
        await GitClient.RunAsync(repo.Root, ["add", "-A"]);
        await GitClient.RunAsync(repo.Root, ["-c", "user.name=a", "-c", "user.email=a@example.com", "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "c"]);
        return await repo.Git.GetCommitAsync("HEAD");
    }

    // A repository whose second commit, the red step's, adds Red and changes tests/Old.cs; the record is in Root/.run.
    private static async Task<(Repo Repo, string RunFolder, string RedCommit)> RedStepAsync()
    {
        var repo = new Repo();
        await repo.InitAsync(new Dictionary<string, string> { [".gitignore"] = ".run/\n", ["tests/Old.cs"] = "// old\n" });
        var start = await repo.Git.GetCommitAsync("HEAD");
        repo.Write(Red, "// red\n");
        repo.Write("tests/Old.cs", "// changed by the red step\n");
        repo.Write("src/NotATest.cs", "// outside the test paths\n");
        var red = await CommitAsync(repo);
        var runFolder = Path.Combine(repo.Root, ".run");
        Directory.CreateDirectory(runFolder);
        await RedTestFiles.SaveAsync(repo.Git, runFolder, start, red, [], TestPaths, CancellationToken.None);
        return (repo, runFolder, red);
    }

    private static Task<IReadOnlyList<string>> UnchangedAsync(Repo repo, string runFolder, string head) =>
        RedTestFiles.UnchangedAsync(repo.Git, runFolder, head, CancellationToken.None);

    [Fact]
    public async Task Only_a_test_file_the_step_created_is_recorded()
    {
        var (repo, runFolder, red) = await RedStepAsync();
        using var _ = repo;

        Assert.Equal([Red], await UnchangedAsync(repo, runFolder, red));
    }

    [Fact]
    public async Task A_second_run_of_the_step_keeps_the_files_of_the_first_as_it_left_them()
    {
        var (repo, runFolder, red) = await RedStepAsync();
        using var _ = repo;
        var carried = await UnchangedAsync(repo, runFolder, red);
        repo.Write(Red, "// changed by the red step again\n");
        repo.Write("tests/MoreTests.cs", "// more\n");
        var head = await CommitAsync(repo);

        await RedTestFiles.SaveAsync(repo.Git, runFolder, red, head, carried, TestPaths, CancellationToken.None);

        Assert.Equal(["tests/MoreTests.cs", Red], (await UnchangedAsync(repo, runFolder, head)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("mode")]
    [InlineData("link")]
    public async Task A_file_that_is_no_longer_what_the_step_committed_is_not_unchanged(string change)
    {
        var (repo, runFolder, _) = await RedStepAsync();
        using var dispose = repo;
        var file = Path.Combine(repo.Root, "tests", "NewTests.cs");
        switch (change)
        {
            case "edit":
                repo.Write(Red, "// other\n");
                break;
            case "delete":
                File.Delete(file);
                break;
            case "rename":
                File.Move(file, Path.Combine(repo.Root, "tests", "Renamed.cs"));
                break;
            default:
                // The index is written directly, so the case also runs where the file system has no modes or links.
                var blob = (await GitClient.RunAsync(repo.Root, ["rev-parse", $"HEAD:{Red}"])).StandardOutput.Trim();
                await GitClient.RunAsync(repo.Root, ["update-index", "--cacheinfo", $"{(change == "mode" ? "100755" : "120000")},{blob},{Red}"]);
                await GitClient.RunAsync(repo.Root, ["-c", "user.name=a", "-c", "user.email=a@example.com", "-c", "commit.gpgsign=false", "commit", "-m", "c"]);
                break;
        }

        var head = change is "mode" or "link" ? await repo.Git.GetCommitAsync("HEAD") : await CommitAsync(repo);

        Assert.Empty(await UnchangedAsync(repo, runFolder, head));
    }

    [Fact]
    public async Task A_replace_ref_cannot_make_a_changed_file_look_unchanged()
    {
        var (repo, runFolder, red) = await RedStepAsync();
        using var _ = repo;
        repo.Write(Red, "// weakened\n");
        var head = await CommitAsync(repo);
        await GitClient.RunAsync(repo.Root, ["replace", "-f", head, red]);

        Assert.Empty(await UnchangedAsync(repo, runFolder, head));
    }

    [Fact]
    public async Task An_unknown_head_or_no_record_vouches_for_nothing()
    {
        var (repo, runFolder, red) = await RedStepAsync();
        using var _ = repo;

        Assert.Empty(await UnchangedAsync(repo, runFolder, new string('0', 40)));
        RedTestFiles.Delete(runFolder);
        Assert.Empty(await UnchangedAsync(repo, runFolder, red));
    }

    [Fact]
    public void Removing_the_record_of_a_run_folder_that_is_not_there_does_nothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N"), "run");

        RedTestFiles.Delete(folder);

        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(FileChangeKind.Added, false)]
    [InlineData(FileChangeKind.Renamed, false)]
    [InlineData(FileChangeKind.Modified, true)]
    [InlineData(FileChangeKind.Deleted, true)]
    public void Only_a_file_that_is_new_against_the_judged_base_is_left_out(FileChangeKind kind, bool reported)
    {
        var change = new FileChange(Red, kind, 1, 0, kind == FileChangeKind.Renamed ? "src/Code.cs" : null);

        var decision = Judge([Red], change, new AutopilotConfig { WritablePaths = ["src/**", "tests/**"] });

        Assert.Equal(reported, decision.Findings.Any(f => f.RuleId == "scope.task-paths"));
    }

    private static GateDecision Judge(string[] unchanged, FileChange change, AutopilotConfig config) =>
        MergeGate.Evaluate(
            new GateInput([change], new TestFacts(true, true, 1, 1, 0, "log"),
                new Evidence("1", new TriageResult(TriageLabel.AgentReady, "r", [], RiskLevel.Low, TaskPaths: ["src/**"]), null, null) { UnchangedRedTests = unchanged }),
            config);

    [Theory]
    [InlineData("tests/NewTests.cs", false)]
    [InlineData("tests/newtests.cs", true)]
    [InlineData("tests\\NewTests.cs", true)]
    [InlineData("tests/./NewTests.cs", true)]
    public void The_gate_matches_the_path_as_git_spells_it(string changed, bool reported)
    {
        var decision = Judge([Red], new FileChange(changed, FileChangeKind.Added, 1, 0), new AutopilotConfig { WritablePaths = ["tests/**"] });

        Assert.Equal(reported, decision.Findings.Any(f => f.RuleId == "scope.task-paths"));
    }

    [Fact]
    public void A_file_outside_the_test_paths_is_reported_even_when_it_is_listed()
    {
        var decision = Judge(["other/Code.cs"], new FileChange("other/Code.cs", FileChangeKind.Added, 1, 0), new AutopilotConfig());

        Assert.Contains(decision.Findings, f => f.RuleId == "scope.task-paths");
    }

    [Fact]
    public void A_rename_onto_a_listed_path_still_reports_the_old_path()
    {
        var decision = Judge([Red], new FileChange(Red, FileChangeKind.Renamed, 0, 0, "other/Code.cs"), new AutopilotConfig { WritablePaths = ["tests/**"] });

        var finding = Assert.Single(decision.Findings, f => f.RuleId == "scope.task-paths");
        Assert.Contains("other/Code.cs", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Red, finding.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("paths.allowed")]
    [InlineData("paths.protected")]
    [InlineData("paths.risk")]
    public void The_other_path_rules_judge_a_listed_file_as_before(string rule)
    {
        var path = rule == "paths.protected" ? ".autopilot/tests/NewTests.cs" : Red;
        var config = new AutopilotConfig
        {
            WritablePaths = rule == "paths.allowed" ? ["src/**"] : ["**"],
            RiskPaths = rule == "paths.risk" ? ["tests/**"] : [],
            Gate = new GateConfig { TestPaths = ["**/tests/**", "tests/**"] },
        };

        var decision = Judge([path], new FileChange(path, FileChangeKind.Added, 1, 0), config);

        Assert.Contains(decision.Findings, f => f.RuleId == rule);
    }
}
