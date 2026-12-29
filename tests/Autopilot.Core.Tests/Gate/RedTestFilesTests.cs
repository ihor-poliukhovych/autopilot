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

    // main holds what the base tip has; the record and the judged head are on a task branch from the commit before.
    private static async Task<IReadOnlyList<string>?> ForGateAsync(Action<Repo> onBase, string baseBranch = "main", string? originOnly = null)
    {
        var (repo, runFolder, red) = await RedStepAsync();
        using var _ = repo;
        var start = (await GitClient.RunAsync(repo.Root, ["rev-parse", $"{red}~1"])).StandardOutput.Trim();
        await GitClient.RunAsync(repo.Root, ["branch", "task", red]);
        await GitClient.RunAsync(repo.Root, ["reset", "--hard", start]);
        onBase(repo);
        // Not CommitAsync: its "add -A" would drop an entry that a case wrote to the index only.
        await GitClient.RunAsync(repo.Root, ["add", "--ignore-removal", "."]);
        await GitClient.RunAsync(repo.Root, ["-c", "user.name=a", "-c", "user.email=a@example.com", "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "base"]);
        if (originOnly is not null)
        {
            repo.Write(originOnly, "// pushed by another\n");
            var pushed = await CommitAsync(repo);
            await GitClient.RunAsync(repo.Root, ["update-ref", "refs/remotes/origin/main", pushed]);
            await GitClient.RunAsync(repo.Root, ["reset", "--hard", "HEAD~1"]);
            repo.Write("diverged.txt", "local\n");
            await CommitAsync(repo);
        }

        return await RedTestFiles.ForGateAsync(repo.Git, new AutopilotConfig { BaseBranch = baseBranch }, runFolder, start, red, CancellationToken.None);
    }

    [Theory]
    [InlineData("tests/Other.cs")]
    [InlineData("tests/NewTests.cs.bak")]
    public async Task A_base_tip_with_nothing_at_the_path_keeps_the_exception(string other)
    {
        Assert.Equal([Red], await ForGateAsync(repo => repo.Write(other, "// other\n")));
    }

    [Theory]
    [InlineData("tests/NewTests.cs")]
    [InlineData("tests/newtests.cs")]
    [InlineData("Tests/NewTests.cs")]
    [InlineData("tests/NewTests.cs/inside.txt")]
    public async Task A_file_or_folder_of_the_base_tip_at_the_path_ends_the_exception(string taken)
    {
        Assert.Null(await ForGateAsync(repo => repo.Write(taken, "// theirs\n")));
    }

    [Fact]
    public async Task A_file_of_the_base_tip_where_the_path_needs_a_folder_ends_the_exception()
    {
        Assert.Null(await ForGateAsync(repo =>
        {
            GitClient.RunAsync(repo.Root, ["rm", "-r", "-q", "tests"]).GetAwaiter().GetResult();
            repo.Write("tests", "a file\n");
        }));
    }

    [Theory]
    [InlineData("120000")]
    [InlineData("160000")]
    public async Task A_link_or_a_submodule_of_the_base_tip_at_the_path_ends_the_exception(string mode)
    {
        Assert.Null(await ForGateAsync(repo =>
        {
            // Written to the index directly, so it also runs where the file system has no links.
            var id = GitClient.RunAsync(repo.Root, ["rev-parse", "HEAD"]).GetAwaiter().GetResult().StandardOutput.Trim();
            if (mode == "120000")
            {
                id = GitClient.RunAsync(repo.Root, ["rev-parse", "HEAD:tests/Old.cs"]).GetAwaiter().GetResult().StandardOutput.Trim();
            }

            GitClient.RunAsync(repo.Root, ["update-index", "--add", "--cacheinfo", $"{mode},{id},{Red}"]).GetAwaiter().GetResult();
        }));
    }

    [Fact]
    public async Task A_base_branch_that_cannot_be_read_ends_the_exception() =>
        Assert.Null(await ForGateAsync(_ => { }, baseBranch: "gone"));

    [Fact]
    public async Task A_file_only_on_the_remote_branch_of_a_diverged_base_ends_the_exception() =>
        Assert.Null(await ForGateAsync(_ => { }, originOnly: Red));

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
