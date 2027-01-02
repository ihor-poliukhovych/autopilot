using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>The integration branch against a real temporary git repository, and the unattended pool through the command line with a fake agent.</summary>
[Trait("Category", "E2E")]
public sealed class PoolUnattendedCliTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeSchedulerForPool _scheduler = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Out, string Err)> RunWithAsync(Func<CliContext, CliContext> adjust, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = adjust(new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            Scheduler = _scheduler,
            IsProcessAlive = _ => true,
            Program = ("autopilot", []),
        });
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private Task<(int Exit, string Out, string Err)> Cli(params string[] args) => RunWithAsync(c => c, args);

    // ---------- integration branch on a real repository ----------

    private static AutopilotConfig Config(Func<AutopilotConfig, AutopilotConfig>? change = null) =>
        (change ?? (c => c))(new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
            Pool = new PoolConfig { Integration = new IntegrationConfig { Verify = IntegrationVerifyModes.Always } },
        });

    private static AutopilotConfig SkippingConfig() =>
        Config(c => c with { Pool = c.Pool with { Integration = new IntegrationConfig { Verify = IntegrationVerifyModes.Changed } } });

    [Fact]
    public async Task A_merge_that_is_exactly_the_tree_the_gate_checked_is_not_built_and_tested_again()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var calls = 0;
        var service = Service(repo, SkippingConfig(), (_, _) => { calls++; return Task.FromResult((false, FailingOutput)); });
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");

        var merged = await service.MergeAsync("1", "autopilot/1", default);

        Assert.True(merged.Merged, merged.Message);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_merge_that_differs_from_the_checked_tree_is_still_built_and_tested()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var calls = 0;
        var service = Service(repo, SkippingConfig(), (_, _) => { calls++; return Task.FromResult((true, string.Empty)); });
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        await TaskBranchAsync(repo, "autopilot/2", "src/two.cs", "class Two {}\n");
        Assert.True((await service.MergeAsync("1", "autopilot/1", default)).Merged);
        Assert.Equal(0, calls); // the first one was the checked tree

        Assert.True((await service.MergeAsync("2", "autopilot/2", default)).Merged);

        Assert.Equal(1, calls); // the second one brings task 1 along: nobody checked that tree
    }

    [Fact]
    public async Task Issue_207_a_task_merged_into_a_dropped_integration_branch_is_carried_into_the_new_one()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var service = Service(repo, Config());
        var first = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/a"))!;
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        await TaskBranchAsync(repo, "autopilot/2", "src/two.cs", "class Two {}\n");
        Assert.True((await service.MergeAsync("1", "autopilot/1", default)).Merged);
        Assert.True((await service.MergeAsync("2", "autopilot/2", default)).Merged);
        // A task that reached the base branch is not carried.
        await repo.GitAsync("merge", "-q", "--no-edit", "autopilot/2");
        Assert.True(service.StartNew());

        var second = await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/b");

        Assert.Equal("integration/b", second);
        Assert.Equal(["1"], service.LastCarry.Carried);
        Assert.Empty(service.LastCarry.PutBack);
        Assert.Contains("class One {}", await repo.GitAsync("show", "integration/b:src/one.cs"), StringComparison.Ordinal);
        Assert.Equal("1", Assert.Single(service.Info().Merges).WorkItemId);
        Assert.Contains("task 1", service.FinalPrText().Body, StringComparison.Ordinal);
        Assert.Empty(new PoolService(new Ws(WorkspacePath), "demo").List());

        // A stored branch that exists carries nothing, and a second start does not carry the task twice.
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/c");
        Assert.Empty(service.LastCarry.Carried);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task A_carry_that_conflicts_leaves_the_new_branch_alone_and_puts_the_task_back_in_the_pool()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var service = Service(repo, Config());
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/a");
        await TaskBranchAsync(repo, "autopilot/1", "src/a.cs", "class One {}\n");
        await TaskBranchAsync(repo, "autopilot/2", "src/two.cs", "class Two {}\n");
        Assert.True((await service.MergeAsync("1", "autopilot/1", default)).Merged);
        Assert.True((await service.MergeAsync("2", "autopilot/2", default)).Merged);
        repo.Write("src/a.cs", "class Other {}\n");
        await repo.Git.CommitAllAsync(repo.Root, "main moved");
        await repo.GitAsync("branch", "-D", "autopilot/2");
        service.StartNew();

        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/b");

        Assert.Empty(service.LastCarry.Carried);
        Assert.Equal(["1", "2"], service.LastCarry.PutBack.Select(p => p.WorkItemId).ToArray());
        Assert.Equal((await repo.GitAsync("rev-parse", "main")).Trim(), (await repo.GitAsync("rev-parse", "integration/b")).Trim());
        Assert.Empty(service.Info().Merges);
        Assert.Equal(["1", "2"], new PoolService(new Ws(WorkspacePath), "demo").List().Select(e => e.WorkItemId).ToArray());
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");
        Assert.Contains("conflicts", Assert.Single(state.Notes("1")), StringComparison.Ordinal);
        Assert.Contains("no longer exists", Assert.Single(state.Notes("2")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_carry_stopped_partway_is_finished_by_the_next_run_on_the_stored_branch()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var stop = false;
        var service = Service(repo, Config(), (_, _) => stop ? throw new OperationCanceledException() : Task.FromResult((true, string.Empty)));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/a");
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        await TaskBranchAsync(repo, "autopilot/2", "src/two.cs", "class Two {}\n");
        await TaskBranchAsync(repo, "autopilot/3", "src/three.cs", "class Three {}\n");
        foreach (var id in new[] { "1", "2", "3" })
        {
            Assert.True((await service.MergeAsync(id, "autopilot/" + id, default)).Merged);
        }

        service.StartNew();
        stop = true; // Ctrl+C or Pause now during the first carry's build and test
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/b"));
        Assert.Empty(service.Info().Merges);

        stop = false;
        var branch = await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/other");

        Assert.Equal("integration/b", branch); // the stored branch wins
        Assert.Equal(["1", "2", "3"], service.LastCarry.Carried);
        Assert.Equal(["1", "2", "3"], service.Info().Merges.Select(m => m.WorkItemId).ToArray());

        // Finished: the next run carries nothing again.
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        Assert.Empty(service.LastCarry.Carried);
        Assert.Equal(3, service.Info().Merges.Count);
    }

    private IntegrationService Service(TestRepo repo, AutopilotConfig config, Func<string, CancellationToken, Task<(bool Ok, string Message)>>? verify = null) =>
        new(new Ws(WorkspacePath), "demo", repo.Git, config, repo.WorktreeRoot, verify ?? ((_, _) => Task.FromResult((true, string.Empty))));

    private static async Task<string> TaskBranchAsync(TestRepo repo, string name, string file, string content)
    {
        await repo.GitAsync("checkout", "-q", "-b", name, "main");
        repo.Write(file, content);
        await repo.Git.CommitAllAsync(repo.Root, "task " + name);
        await repo.GitAsync("checkout", "-q", "main");
        return name;
    }

    [Fact]
    public async Task The_integration_branch_starts_from_the_base_and_a_green_task_is_merged_into_it_only()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var mainBefore = (await repo.GitAsync("rev-parse", "main")).Trim();
        var service = Service(repo, Config());
        var now = new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero);

        var branch = await service.EnsureBranchAsync(now, default);
        Assert.StartsWith("integration/", branch, StringComparison.Ordinal);
        Assert.Equal(branch, await service.EnsureBranchAsync(now.AddDays(3), default)); // the same branch for the next run
        Assert.Equal(mainBefore, (await repo.GitAsync("rev-parse", branch!)).Trim());

        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        var merged = await service.MergeAsync("1", "autopilot/1", default);

        Assert.True(merged.Merged, merged.Message);
        Assert.Contains("class One {}", await repo.GitAsync("show", $"{branch}:src/one.cs"), StringComparison.Ordinal);
        Assert.Equal(mainBefore, (await repo.GitAsync("rev-parse", "main")).Trim()); // the base branch is untouched
        Assert.Equal("chore: merge task 1", (await repo.GitAsync("log", "-1", "--format=%s", branch!)).Trim());
        var info = service.Info();
        Assert.Equal(branch, info.Branch);
        Assert.Equal("1", Assert.Single(info.Merges).WorkItemId);
        Assert.False(Directory.Exists(Path.Combine(repo.WorktreeRoot, IntegrationService.WorktreeName)));
    }

    [Fact]
    public async Task A_new_integration_branch_is_pushed_with_its_upstream_before_any_task_targets_it()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var bare = _temp.Combine("remote.git");
        Directory.CreateDirectory(bare);
        Assert.True((await GitClient.RunAsync(bare, ["init", "--bare", "--quiet"])).Succeeded);
        await repo.GitAsync("remote", "add", "origin", bare);
        var service = Service(repo, Config());

        var branch = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;

        var remote = await GitClient.RunAsync(bare, ["rev-parse", "refs/heads/" + branch]);
        Assert.True(remote.Succeeded, remote.StandardError);
        Assert.Equal((await repo.GitAsync("rev-parse", branch)).Trim(), remote.StandardOutput.Trim());
        Assert.Equal($"refs/remotes/origin/{branch}", (await repo.GitAsync("rev-parse", "--symbolic-full-name", branch + "@{upstream}")).Trim());
        Assert.False((await GitClient.RunAsync(bare, ["rev-parse", "--verify", "--quiet", "refs/heads/main"])).Succeeded); // only that branch went
    }

    [Fact]
    public async Task A_failed_push_of_the_integration_branch_does_not_stop_the_pool()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        await repo.GitAsync("remote", "add", "origin", _temp.Combine("does-not-exist.git"));

        var branch = await Service(repo, Config()).EnsureBranchAsync(DateTimeOffset.UtcNow, default);

        Assert.StartsWith("integration/", branch, StringComparison.Ordinal);
    }

    private static string FailingOutput => "Build FAILED.\nsrc/One.cs(3,5): error CS1002: ; expected\nsrc/One.cs(4,1): error CS0103: name missing\n    0 Warning(s)\n    2 Error(s)";

    [Fact]
    public async Task A_failed_check_is_run_twice_saves_the_full_output_and_puts_error_lines_in_the_message()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var calls = 0;
        var service = Service(repo, Config(), (_, _) => { calls++; return Task.FromResult((false, FailingOutput)); });
        var branch = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        var before = (await repo.GitAsync("rev-parse", branch)).Trim();
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        var log = _temp.Combine("runs", "1", "post-merge-check.log");

        var merged = await service.MergeAsync("1", "autopilot/1", default, log);

        Assert.False(merged.Merged);
        Assert.Equal(2, calls);
        Assert.Contains("error CS1002", merged.Message, StringComparison.Ordinal);
        Assert.Contains("error CS0103", merged.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(log));
        var text = File.ReadAllText(log);
        Assert.Contains("error CS1002: ; expected", text, StringComparison.Ordinal);
        Assert.Contains("2 Error(s)", text, StringComparison.Ordinal);
        Assert.Equal(before, (await repo.GitAsync("rev-parse", branch)).Trim());
        Assert.Empty(service.Info().Merges);
    }

    [Fact]
    public async Task A_check_that_passes_on_the_retry_keeps_the_merge_and_writes_no_log()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var calls = 0;
        var service = Service(repo, Config(), (_, _) => Task.FromResult(++calls == 1 ? (false, FailingOutput) : (true, string.Empty)));
        var branch = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        var log = _temp.Combine("runs", "1", "post-merge-check.log");

        var merged = await service.MergeAsync("1", "autopilot/1", default, log);

        Assert.True(merged.Merged, merged.Message);
        Assert.Equal(2, calls);
        Assert.Equal("1", Assert.Single(service.Info().Merges).WorkItemId);
        Assert.Contains("class One {}", await repo.GitAsync("show", $"{branch}:src/one.cs"), StringComparison.Ordinal);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task A_retry_that_cannot_set_up_its_checkout_still_undoes_the_merge()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var service = Service(repo, Config(), (_, _) => Task.FromResult((false, FailingOutput)));
        var branch = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        var before = (await repo.GitAsync("rev-parse", branch)).Trim();
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        Directory.CreateDirectory(repo.WorktreeRoot);
        File.WriteAllText(Path.Combine(repo.WorktreeRoot, IntegrationService.WorktreeName + "-check"), "in the way"); // the fresh checkout cannot be created
        var log = _temp.Combine("runs", "1", "post-merge-check.log");

        var merged = await service.MergeAsync("1", "autopilot/1", default, log);

        Assert.False(merged.Merged);
        Assert.Equal(before, (await repo.GitAsync("rev-parse", branch)).Trim());
        Assert.Empty(service.Info().Merges);
        Assert.True(File.Exists(log));
    }

    [Fact]
    public async Task IntegrateAsync_saves_the_check_log_in_the_run_folder_of_the_data_folder()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var service = Service(repo, Config(), (_, _) => Task.FromResult((false, FailingOutput)));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");
        var data = _temp.Combine("custom-data");
        var tasks = new PipelinePoolTasks(null!, null!, new TriageStore(repo.Root, data), null, repo.Git, Config(), service);

        var result = await tasks.IntegrateAsync(new ImplementResult("1", ImplementOutcome.Published, "ok", "autopilot/1"), default);

        Assert.False(result!.Merged);
        var log = Path.Combine(ProjectPaths.RunFolder(repo.Root, "1", data), "post-merge-check.log");
        Assert.True(File.Exists(log));
        Assert.Contains("error CS1002", File.ReadAllText(log), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "1"), "post-merge-check.log")));
    }

    [Fact]
    public async Task A_passing_check_is_not_retried_and_a_conflict_is_not_checked_at_all()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var calls = 0;
        var service = Service(repo, Config(), (_, _) => { calls++; return Task.FromResult((true, string.Empty)); });
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "one\n");
        await TaskBranchAsync(repo, "autopilot/2", "src/one.cs", "two\n");
        var log = _temp.Combine("runs", "1", "post-merge-check.log");

        Assert.True((await service.MergeAsync("1", "autopilot/1", default, log)).Merged);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(log));

        var conflict = await service.MergeAsync("2", "autopilot/2", default, log);
        Assert.False(conflict.Merged);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_task_whose_build_or_tests_fail_is_not_kept_in_the_integration_branch()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var service = Service(repo, Config(), (_, _) => Task.FromResult((false, "Test failed.")));
        var branch = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        var before = (await repo.GitAsync("rev-parse", branch)).Trim();
        await TaskBranchAsync(repo, "autopilot/1", "src/one.cs", "class One {}\n");

        var merged = await service.MergeAsync("1", "autopilot/1", default);

        Assert.False(merged.Merged);
        Assert.Contains("Test failed.", merged.Message, StringComparison.Ordinal);
        Assert.Equal(before, (await repo.GitAsync("rev-parse", branch)).Trim());
        Assert.Empty(service.Info().Merges);
    }

    [Fact]
    public async Task A_task_that_conflicts_with_earlier_work_is_refused_and_the_branch_is_left_alone()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "line\n" });
        var service = Service(repo, Config());
        var branch = (await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        await TaskBranchAsync(repo, "autopilot/1", "src/a.cs", "first\n");
        await TaskBranchAsync(repo, "autopilot/2", "src/a.cs", "second\n");

        Assert.True((await service.MergeAsync("1", "autopilot/1", default)).Merged);
        var head = (await repo.GitAsync("rev-parse", branch)).Trim();
        var conflict = await service.MergeAsync("2", "autopilot/2", default);

        Assert.False(conflict.Merged);
        Assert.Contains("conflicts", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(["src/a.cs"], conflict.ConflictFiles);
        Assert.Contains("src/a.cs", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(head, (await repo.GitAsync("rev-parse", branch)).Trim());
    }

    [Theory]
    [InlineData("main", "main")]
    [InlineData("integration/x", "integration/x")]
    public async Task The_pool_refuses_to_use_the_base_branch_as_the_integration_branch(string branch, string baseBranch)
    {
        using var repo = await TestRepo.CreateAsync();
        var config = Config(c => c with { BaseBranch = baseBranch, Pool = c.Pool with { Integration = new IntegrationConfig { Branch = branch } } });
        var service = Service(repo, config);

        await Assert.ThrowsAsync<GitException>(() => service.EnsureBranchAsync(DateTimeOffset.UtcNow, default));
    }

    [Fact]
    public async Task Integration_off_makes_no_branch()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, Config(c => c with { Pool = c.Pool with { Integration = new IntegrationConfig { Enabled = false } } }));
        Assert.Null(await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default));
        Assert.Null(service.CurrentBranch());
    }

    [Fact]
    public async Task The_final_pr_is_opened_as_a_draft_and_nothing_is_marked_ready_or_merged()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, Config(c => c with { Pool = c.Pool with { Integration = new IntegrationConfig { Branch = "integration/night" } } }));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await Assert.ThrowsAsync<GitException>(() => service.OpenFinalPrAsync(null, default)); // nothing merged yet

        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "class Seven {}\n");
        await service.MergeAsync("7", "autopilot/7", default);
        var calls = new List<string>();

        var url = await service.OpenFinalPrAsync((file, args, _) =>
        {
            calls.Add(file + " " + string.Join(' ', args.Take(4)));
            return Task.FromResult(new ProcessResult(0, "https://example.test/pr/9\n", string.Empty, string.Empty, false, TimeSpan.Zero));
        }, default);

        Assert.Equal("https://example.test/pr/9", url);
        Assert.Equal("https://example.test/pr/9", service.Info().FinalPrUrl);
        Assert.Equal(["git push --set-upstream origin integration/night", "gh pr create --draft --base"], calls);
        Assert.DoesNotContain(calls, c => c.Contains("merge", StringComparison.OrdinalIgnoreCase) || c.Contains("ready", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_final_pr_title_is_conventional_for_one_task_and_for_several_and_the_body_lists_every_branch()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, Config(c => c with { Pool = c.Pool with { Integration = new IntegrationConfig { Branch = "integration/night" } } }));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        var pattern = new System.Text.RegularExpressions.Regex(@"^[a-z]+\([a-z-]+\): \S.*$");

        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "class Seven {}\n");
        await service.MergeAsync("7", "autopilot/7", default);
        var one = service.FinalPrText();
        Assert.Matches(pattern, one.Title);
        Assert.StartsWith("feat(pool): ", one.Title, StringComparison.Ordinal);
        Assert.Contains("task 7", one.Title, StringComparison.Ordinal);

        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs", "class Eight {}\n");
        await service.MergeAsync("8", "autopilot/8", default);
        var many = service.FinalPrText();
        Assert.Matches(pattern, many.Title);
        Assert.Equal("feat(pool): merge 2 tasks from integration/night", many.Title);
        Assert.Contains("`autopilot/7`", many.Body, StringComparison.Ordinal);
        Assert.Contains("`autopilot/8`", many.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_id_conventional_style_the_final_pr_title_starts_with_the_task_id()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, Config(c => c with { CommitStyle = CommitStyles.IdConventional, Pool = c.Pool with { Integration = new IntegrationConfig { Branch = "integration/night" } } }));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        var pattern = new System.Text.RegularExpressions.Regex(PrTitlePattern());

        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "class Seven {}\n");
        await service.MergeAsync("7", "autopilot/7", default);
        Assert.Equal("#7 feat(pool): merge task 7 from integration/night", service.FinalPrText().Title);
        Assert.Matches(pattern, service.FinalPrText().Title);

        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs", "class Eight {}\n");
        await service.MergeAsync("8", "autopilot/8", default);
        Assert.Equal("feat(pool): merge 2 tasks from integration/night", service.FinalPrText().Title);
    }

    [Fact]
    public async Task With_the_id_conventional_style_a_group_branch_puts_the_group_id_first()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, Config(c => c with { CommitStyle = CommitStyles.IdConventional }));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/20261205-group-767");

        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "class Seven {}\n");
        await service.MergeAsync("7", "autopilot/7", default);
        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs", "class Eight {}\n");
        await service.MergeAsync("8", "autopilot/8", default);

        var title = service.FinalPrText().Title;
        Assert.Equal("#767 feat(pool): merge 2 tasks from integration/20261205-group-767", title);
        Assert.Matches(new System.Text.RegularExpressions.Regex(PrTitlePattern()), title);
    }

    [Fact]
    public async Task With_the_conventional_style_a_group_branch_title_has_no_id()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, Config());
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default, "integration/20261205-group-767");

        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "class Seven {}\n");
        await service.MergeAsync("7", "autopilot/7", default);

        Assert.Equal("feat(pool): merge task 7 from integration/20261205-group-767", service.FinalPrText().Title);
    }

    /// <summary>The pattern of the repository's pull request title check, read from <c>.github/workflows/pr-title.yml</c>.</summary>
    private static string PrTitlePattern()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, ".github", "workflows", "pr-title.yml");
            if (File.Exists(file))
            {
                var line = File.ReadAllLines(file).Select(l => l.Trim()).First(l => l.StartsWith("pattern='", StringComparison.Ordinal));
                return line["pattern='".Length..^1];
            }
        }

        throw new FileNotFoundException("The repository's .github/workflows/pr-title.yml was not found above the test folder.");
    }

    // ---------- command line ----------

    private async Task<TestRepo> AddProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["src/a.cs"] = "class A {}\n" });
        Assert.Equal(0, (await Cli("project", "add", "demo", "--repo", repo.Root)).Exit);
        var settings = new ProjectSettingsService(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo"));
        settings.Save(JsonNode("""{ "commands": { "build": "echo build", "test": "echo test" }, "writablePaths": ["src/**", "tests/**"] }"""));
        return repo;
    }

    private static System.Text.Json.Nodes.JsonObject JsonNode(string json) => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)!;

    [Fact]
    public async Task Pool_settings_are_shown_changed_and_checked()
    {
        using var repo = await AddProjectAsync();

        var changed = await Cli("pool", "settings", "--concurrency", "2", "--unattended", "true", "--max-agent-runs", "6", "--project", "demo");
        Assert.Equal(0, changed.Exit);
        var config = ConfigLoader.Load(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo"));
        Assert.True(config.Pool.Unattended);
        Assert.Equal(2, config.Pool.Concurrency);
        Assert.Equal(6, config.Pool.Budget.MaxAgentRuns);
        Assert.Contains("\"concurrency\": 2", (await Cli("pool", "settings", "--project", "demo")).Out, StringComparison.Ordinal);

        var refused = await Cli("pool", "settings", "--concurrency", "9", "--project", "demo");
        Assert.Equal(1, refused.Exit);
        Assert.Contains("pool.concurrency", refused.Err, StringComparison.Ordinal);
        Assert.Equal(2, ConfigLoader.Load(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo")).Pool.Concurrency);
    }

    [Fact]
    public async Task Pool_parked_says_how_often_the_master_answered_and_why_the_task_is_still_there()
    {
        using var repo = await AddProjectAsync();
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");
        var at = new DateTimeOffset(2026, 12, 2, 18, 47, 0, TimeSpan.Zero);
        state.AddDecision("22", DecisionKinds.Answer, "Should it stay parked?", "Keep it parked.", "A person decided.", "other", at.AddHours(-1));
        state.AddDecision("22", DecisionKinds.Answer, "Should it stay parked?", "Yes, keep it parked.", "Same.", "other", at);
        state.Park("22", "other", ParkTexts.MasterStopped(2, "needs-human", "A person decided. Should it stay parked?"), at);
        state.Park("590", null, "It failed 2 time(s) and the retries are used up.", at);

        var text = (await Cli("pool", "parked", "--project", "demo")).Out;
        var json = JsonDocument.Parse((await Cli("pool", "parked", "--json", "--project", "demo")).Out).RootElement;

        Assert.Contains("The master answered 2 times and stopped. Last answer (", text, StringComparison.Ordinal);
        Assert.Contains("Yes, keep it parked. Why it is still here: After the answer triage still says needs-human: A person decided. You: Decide: Should it stay parked?", text, StringComparison.Ordinal);
        Assert.Single(text.ReplaceLineEndings("\n").Split("\n"), l => l.Contains("The master answered", StringComparison.Ordinal));
        var rows = json.EnumerateArray().ToDictionary(e => e.GetProperty("workItemId").GetString()!);
        Assert.Equal(2, rows["22"].GetProperty("master").GetProperty("answers").GetInt32());
        Assert.Equal(JsonValueKind.Null, rows["590"].GetProperty("master").ValueKind);
        Assert.Contains("retries are used up", rows["590"].GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_unpark_refuses_while_a_dependency_is_open_outside_the_pool_and_names_each_one()
    {
        using var repo = await AddProjectAsync();
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("a"); // 1
        tasks.Add("b"); // 2
        tasks.Add("c", labels: ["depends-on:1", "depends-on:2"]); // 3
        var state = new PoolStateStore(ws, "demo");
        state.Park("3", null, "It depends on a task that did not finish.", DateTimeOffset.UtcNow);

        var refused = await Cli("pool", "unpark", "3", "--project", "demo");

        Assert.Equal(1, refused.Exit);
        Assert.Contains("3 waits for 1, which is not in the pool: add 1 first", refused.Out, StringComparison.Ordinal);
        Assert.Contains("3 waits for 2, which is not in the pool: add 2 first", refused.Out, StringComparison.Ordinal);
        Assert.Contains(state.Parked(), p => p.WorkItemId == "3");
        Assert.Empty(new PoolService(ws, "demo").List());

        new PoolService(ws, "demo").Add("1"); // queued
        tasks.Close(2); // closed
        var ok = await Cli("pool", "unpark", "3", "--project", "demo");

        Assert.Equal(0, ok.Exit);
        Assert.Contains("3 is back in the pool.", ok.Out, StringComparison.Ordinal);
        Assert.Empty(state.Parked());
        var again = await Cli("pool", "unpark", "3", "--project", "demo");
        Assert.Equal(1, again.Exit);
        Assert.Contains("3 was not parked.", again.Out, StringComparison.Ordinal);
    }

    private static void BuilderRun(Ws ws, string id, DateTimeOffset at, bool? ends, string role = Autopilot.Core.Runs.AgentRunRoles.Builder)
    {
        var store = new Autopilot.Core.Runs.AgentRunStore(ws, "demo");
        var run = store.Start(id, role, 1, 1, null, at);
        if (ends is { } ok)
        {
            store.Finish(run, at.AddMinutes(5), ok, new Autopilot.Core.TokenUsage(1, 1, 0, 0), null, "m", ok ? null : "usage limit");
        }
    }

    [Fact]
    public void A_comment_is_used_up_only_by_a_finished_builder_run_and_reaches_every_attempt_before_it()
    {
        // Issue 954 and the red-CI send-back of task 1262: runs that crash, stop or hit a limit never acted on the comment.
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("fix"); // 1
        // The task was built and published: a builder run finished before anyone commented.
        BuilderRun(ws, "1", DateTimeOffset.UtcNow.AddHours(-2), true);
        tasks.Comment(1, "Keep the old test.");
        // The CI is red, so it is sent back: the pool writes its CI note as "autopilot" (PoolConflictRequeue.SendBackForCiAsync).
        tasks.Comment(1, "Fix the failed CI of the pull request in this branch.\n- build failed", "autopilot");
        var sentBack = DateTimeOffset.UtcNow.AddHours(1);
        var item = new WorkItem("1", "Fix", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["x"], RiskLevel.Low);

        Assert.Equal(["Keep the old test."], ProjectServices.PersonNotesOf(tasks, "1"));
        BuilderRun(ws, "1", sentBack, null); // first red-CI attempt: started, never ended (crash)
        AssertAttemptsGetOnlyThePersonsComment();
        BuilderRun(ws, "1", sentBack.AddHours(1), false); // usage limit
        AssertAttemptsGetOnlyThePersonsComment();
        BuilderRun(ws, "1", sentBack.AddHours(2), null); // stopped
        AssertAttemptsGetOnlyThePersonsComment();

        void AssertAttemptsGetOnlyThePersonsComment()
        {
            var seen = ProjectServices.PersonNotesOf(tasks, "1");
            Assert.Equal(["Keep the old test."], seen); // the CI note of autopilot is not a person's comment
            var withNotes = item with { PersonNotes = seen };
            Assert.Contains("Keep the old test.", Autopilot.Core.Prompts.PromptLibrary.ImplementerPrompt(withNotes, triage, ["src/**"], new CommandsConfig()), StringComparison.Ordinal);
            Assert.Contains("Keep the old test.", Autopilot.Core.Prompts.PromptLibrary.ReviewerPrompt(withNotes, triage, "diff"), StringComparison.Ordinal);
        }

        // A finished run uses it up; a later comment is still new.
        var done = DateTimeOffset.UtcNow.AddHours(5);
        BuilderRun(ws, "1", done, true);
        Assert.Empty(ProjectServices.PersonNotesOf(tasks, "1"));
    }

    [Fact]
    public void A_finished_fix_run_of_the_test_first_pipeline_uses_a_comment_up()
    {
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("fix"); // 1
        tasks.Comment(1, "Before the run.");
        Assert.Equal(["Before the run."], ProjectServices.PersonNotesOf(tasks, "1"));
        BuilderRun(ws, "1", DateTimeOffset.UtcNow.AddHours(1), true, Autopilot.Core.Pipeline.AutopilotPipeline.FixStepId);

        Assert.Empty(ProjectServices.PersonNotesOf(tasks, "1"));
    }

    [Fact]
    public void A_comment_written_after_a_finished_builder_run_is_a_new_person_note()
    {
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("fix"); // 1
        tasks.Comment(1, "Before the run.");
        Thread.Sleep(50); // pause-allowed: the run must start after the first comment's stored time
        BuilderRun(ws, "1", DateTimeOffset.UtcNow, true);
        Thread.Sleep(50); // pause-allowed: the second comment must be stored after the run started
        tasks.Comment(1, "After the run.");

        Assert.Equal(["After the run."], ProjectServices.PersonNotesOf(tasks, "1"));
    }

    [Fact]
    public async Task Pool_unpark_note_leaves_what_the_inbox_send_back_leaves_and_says_so_only_for_a_local_task()
    {
        using var repo = await AddProjectAsync();
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("by cli"); // 1
        tasks.Add("by inbox"); // 2
        var state = new PoolStateStore(ws, "demo");
        var pool = new PoolService(ws, "demo");
        state.Park("1", null, "Stopped.", DateTimeOffset.UtcNow);
        state.Park("2", null, "Stopped.", DateTimeOffset.UtcNow);

        var cli = await Cli("pool", "unpark", "1", "--note", "Use the old flag.", "--project", "demo");
        Autopilot.Core.Pool.ParkedEndings.RetryWithNote(tasks, state, pool, 2, "Use the old flag.", Autopilot.Core.Tasks.LocalTaskService.DefaultAuthor());

        Assert.Equal(0, cli.Exit);
        Assert.Contains(Autopilot.Core.Pool.ParkedEndings.CommentsGivenToAgent, cli.Out, StringComparison.Ordinal);
        Assert.Empty(state.Parked());
        Assert.Equal(["1", "2"], pool.List().Select(e => e.WorkItemId).Order().ToArray());
        var viaCli = tasks.Show(1)!.Comments.Single().Body;
        Assert.Equal(Autopilot.Core.Pool.ParkedEndings.RetryComment("Use the old flag."), viaCli);
        Assert.Equal(viaCli, tasks.Show(2)!.Comments.Single().Body);
        Assert.Empty(state.Decisions()); // a person's ending records no decision, from either route
        Assert.Equal([viaCli], ProjectServices.PersonNotesOf(tasks, "1"));

        // A tracker copy's comments stay untrusted prompt data, so the message does not promise them to the agent.
        tasks.Import(new Autopilot.Core.Tasks.TaskImport("777", "from tracker", "body", [], false));
        state.Park("777", null, "Stopped.", DateTimeOffset.UtcNow);
        var tracker = await Cli("pool", "unpark", "777", "--project", "demo");
        Assert.Equal(0, tracker.Exit);
        Assert.Contains("777 is back in the pool.", tracker.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("given to the agent", tracker.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_approve_assertions_approves_the_held_changes_and_refuses_a_task_with_none()
    {
        using var repo = await AddProjectAsync();
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("held"); // 1
        tasks.Add("plain"); // 2
        var state = new PoolStateStore(ws, "demo");
        var approvals = new AssertionApprovalStore(ws.ProjectFolder("demo"));
        approvals.Hold("1", "0123456789abcdef", [new AssertionChange("tests/A.cs", "Assert.Equal(1, x)", "Assert.Equal(2, x)")], DateTimeOffset.UtcNow);
        state.Park("1", null, "The gate holds assertion changes.", DateTimeOffset.UtcNow);
        state.Park("2", null, "Something else.", DateTimeOffset.UtcNow);

        var refused = await Cli("pool", "approve-assertions", "2", "--project", "demo");

        Assert.Equal(1, refused.Exit);
        Assert.Contains("no assertion changes waiting", refused.Out, StringComparison.Ordinal);
        Assert.Contains(state.Parked(), p => p.WorkItemId == "2");
        Assert.Empty(tasks.Show(2)!.Comments);

        var ok = await Cli("pool", "approve-assertions", "1", "--project", "demo");

        Assert.Equal(0, ok.Exit);
        Assert.Contains("tests/A.cs: Assert.Equal(1, x) -> Assert.Equal(2, x)", ok.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(state.Parked(), p => p.WorkItemId == "1");
        Assert.Contains(new PoolService(ws, "demo").List(), e => e.WorkItemId == "1");
        Assert.Null(approvals.Pending("1"));
        Assert.Contains("Approved the assertion changes the gate held", Assert.Single(tasks.Show(1)!.Comments).Body, StringComparison.Ordinal);
        Assert.Equal(1, (await Cli("pool", "approve-assertions", "1", "--project", "demo")).Exit);

        // A tracker project: implement parked and held the task under the tracker id it was run with (#891).
        tasks.Import(new Autopilot.Core.Tasks.TaskImport("ado-900", "tracker", "> Work.", [], false, null, 9));
        var held = new ImplementResult("ado-900", ImplementOutcome.Rejected, "held") { AssertionChangeReason = "A person approves the changed assertions." };
        var target = new Autopilot.Cli.ProjectTarget(string.Empty, null, new ProjectRegistry(ws).Get("demo"), ws);
        Autopilot.Cli.Commands.PipelineCommands.ParkHeldAssertions(target, held with { Outcome = ImplementOutcome.Failed }, TextWriter.Null);
        var error = new StringWriter();
        Autopilot.Cli.Commands.PipelineCommands.ParkHeldAssertions(target, held, error);
        Assert.Contains("ado-900: the changed assertions the gate held were not stored", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(state.Parked(), p => p.WorkItemId == "ado-900");
        // The pipeline of a tracker project stores the hold where the approval looks for it (#1152).
        AutopilotPipelineOptions? options = null;
        await ProjectServices.CreatePipelineAsync(repo.Root, new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null), CancellationToken.None,
            dataFolder: ws.ProjectFolder("demo"), trackerCopies: tasks, adjustOptions: o => options = o);
        var ofTracker = options!;
        await ProjectServices.CreatePipelineAsync(repo.Root, new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null), CancellationToken.None,
            source: "local", dataFolder: ws.ProjectFolder("demo"), trackerCopies: tasks, adjustOptions: o => options = o);
        Assert.Null(options!.AssertionApprovals);
        ofTracker.AssertionApprovals!.Hold("ado-900", "0123456789abcdef", [new AssertionChange("tests/B.cs", "a", "b")], DateTimeOffset.UtcNow);
        Autopilot.Cli.Commands.PipelineCommands.ParkHeldAssertions(target, held, error);
        Assert.Equal(ParkCode.AssertionChanges, ParkCodes.CodeOf(Assert.Single(state.Parked(), p => p.WorkItemId == "ado-900")));

        var viaTracker = await Cli("pool", "approve-assertions", "ado-900", "--project", "demo");

        Assert.True(viaTracker.Exit == 0, viaTracker.Out + viaTracker.Err);
        Assert.DoesNotContain(state.Parked(), p => p.WorkItemId == "ado-900");
        Assert.Contains(new PoolService(ws, "demo").List(), e => e.WorkItemId == "ado-900");
        Assert.Null(approvals.Pending("ado-900"));
    }

    [Fact]
    public async Task Pool_approve_assertions_names_the_test_of_each_removal_in_its_output_and_comment()
    {
        using var repo = await AddProjectAsync();
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("held"); // 1
        var approvals = new AssertionApprovalStore(ws.ProjectFolder("demo"));
        approvals.Hold("1", "0123456789abcdef", [new AssertionChange("tests/A.cs", "Assert.True(x)", string.Empty) { Test = "public void A()", TestGone = true }], DateTimeOffset.UtcNow);
        new PoolStateStore(ws, "demo").Park("1", null, "The gate holds assertion changes.", DateTimeOffset.UtcNow);

        var ok = await Cli("pool", "approve-assertions", "1", "--project", "demo");

        const string Place = "in `public void A()`: this test method no longer exists";
        Assert.Contains("Assert.True(x) (removed) " + Place, ok.Out, StringComparison.Ordinal);
        Assert.Contains("`Assert.True(x)` (removed) " + Place, Assert.Single(tasks.Show(1)!.Comments).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_approve_assertions_says_when_the_test_was_not_identified()
    {
        using var repo = await AddProjectAsync();
        var ws = new Ws(WorkspacePath);
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(ws, "demo");
        tasks.Add("held"); // 1
        var approvals = new AssertionApprovalStore(ws.ProjectFolder("demo"));
        approvals.Hold("1", "0123456789abcdef", [new AssertionChange("tests/a.test.js", "expect(x).toBe(1)", string.Empty) { Unidentified = "state" }], DateTimeOffset.UtcNow);
        new PoolStateStore(ws, "demo").Park("1", null, "The gate holds assertion changes.", DateTimeOffset.UtcNow);

        var ok = await Cli("pool", "approve-assertions", "1", "--project", "demo");

        const string Place = "(removed) in a test that was not identified; the approval covers only this state of the file";
        Assert.Contains("expect(x).toBe(1) " + Place, ok.Out, StringComparison.Ordinal);
        Assert.Contains("`expect(x).toBe(1)` " + Place, Assert.Single(tasks.Show(1)!.Comments).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hold_ends_when_the_task_is_parked_for_another_reason()
    {
        using var repo = await AddProjectAsync();
        var ws = new Ws(WorkspacePath);
        new Autopilot.Core.Tasks.LocalTaskService(ws, "demo").Add("held"); // 1
        var approvals = new AssertionApprovalStore(ws.ProjectFolder("demo"));
        var state = new PoolStateStore(ws, "demo");
        approvals.Hold("1", "0123456789abcdef", [new AssertionChange("tests/A.cs", "a", "b")], DateTimeOffset.UtcNow);
        state.Park("1", null, "Held.", DateTimeOffset.UtcNow, ParkCode.AssertionChanges);
        Assert.NotNull(approvals.Pending("1"));

        state.Park("1", null, "Triage asks a person.", DateTimeOffset.UtcNow, ParkCode.AlwaysHuman);

        Assert.Null(approvals.Pending("1"));
        Assert.Equal(1, (await Cli("pool", "approve-assertions", "1", "--project", "demo")).Exit);
    }

    [Fact]
    public void Pool_approve_assertions_is_a_direct_child_of_pool_and_on_no_agent_allow_list()
    {
        var pool = CliApp.CreateRootCommand(new CliContext(TextReader.Null, new StringWriter(), new StringWriter())).Subcommands.Single(c => c.Name == "pool");
        Assert.Contains(pool.Subcommands, c => c.Name == "approve-assertions");
        Assert.DoesNotContain(pool.Subcommands.Single(c => c.Name == "parked").Subcommands, c => c.Name == "approve-assertions");
        Assert.DoesNotContain(pool.Subcommands.Single(c => c.Name == "decisions").Subcommands, c => c.Name == "approve-assertions");

        const string line = "autopilot pool approve-assertions 1 --project demo";
        bool Accepts(string entry) => line == entry || line.StartsWith(entry + " ", StringComparison.Ordinal);
        Assert.DoesNotContain(ScheduledPromptRunner.CliCommandsFor("demo"), Accepts);
        var roles = new RolesConfig();
        foreach (var role in new[] { roles.Triage, roles.Implementer, roles.Reviewer, roles.RedTest, roles.Research, roles.Spec, roles.ReviewGuide, roles.Investigate })
        {
            Assert.DoesNotContain(role.AllowedCommands, Accepts);
        }

        // No built-in MCP server offers an approval (or any approve tool).
        var kb = new Autopilot.Core.Tools.KbToolConnector(_temp.Combine("project"), null, _temp.Combine("idx", "kb.db"), new Autopilot.Core.Knowledge.KbProposalStore(new Ws(WorkspacePath), "demo"), "1");
        var servers = new[]
        {
            Autopilot.Cli.Commands.KbMcpServer.CreateOptions(kb),
            Autopilot.Diagnostics.DiagnosticsServer.CreateOptions(new Autopilot.Diagnostics.JsonlDiagnosticsSource(_temp.Combine("log.jsonl"))),
            Autopilot.AzureDevOps.Mcp.AzureDevOpsMcpServer.CreateOptions(new AzureDevOpsWorkItemCommandTests.FakeWorkItemClient(), null),
        };
        var names = servers.SelectMany(s => s.ToolCollection!.Select(t => t.ProtocolTool.Name)).ToList();
        Assert.NotEmpty(names);
        Assert.DoesNotContain(names, n => n.Contains("approve", StringComparison.OrdinalIgnoreCase) || n.Contains("assertion", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Pool_signals_prints_the_task_signals_of_the_last_24_hours_with_facts_and_evidence_paths()
    {
        using var repo = await AddProjectAsync();
        var events = new PoolRunEventStore(new Ws(WorkspacePath), "demo");
        var now = DateTimeOffset.UtcNow;
        TaskSignal Signal(string task, string kind, DateTimeOffset at) =>
            new(task, kind, TaskSignalKinds.VerdictOf(kind), "abc123", ["The reviewer named docs/adr/0047.md in 2 rounds on one head"], ["runs/" + task + "/review-rounds.json"], at);
        var recent = Signal("762", TaskSignalKinds.SameFinding, now.AddHours(-1));
        var old = Signal("700", TaskSignalKinds.NoCommit, now.AddHours(-30));
        events.Append("run-1", PoolRunEvent.TaskSignal, old.At, old.TaskId, old.ToDetail());
        events.Append("run-1", PoolRunEvent.TaskSignal, recent.At, recent.TaskId, recent.ToDetail());

        var json = JsonDocument.Parse((await Cli("pool", "signals", "--json", "--project", "demo")).Out).RootElement;
        var text = (await Cli("pool", "signals", "--project", "demo")).Out;
        var wide = JsonDocument.Parse((await Cli("pool", "signals", "--json", "--hours", "48", "--project", "demo")).Out).RootElement;
        var bad = await Cli("pool", "signals", "--hours", "0", "--project", "demo");

        var row = Assert.Single(json.EnumerateArray());
        Assert.Equal("762", row.GetProperty("taskId").GetString());
        Assert.Equal("same-finding", row.GetProperty("kind").GetString());
        Assert.Equal("problem", row.GetProperty("verdict").GetString());
        Assert.Contains("docs/adr/0047.md", Assert.Single(row.GetProperty("facts").EnumerateArray()).GetString(), StringComparison.Ordinal);
        Assert.Equal("runs/762/review-rounds.json", Assert.Single(row.GetProperty("evidence").EnumerateArray()).GetString());
        Assert.Contains("task 762", text, StringComparison.Ordinal);
        Assert.Contains("evidence: runs/762/review-rounds.json", text, StringComparison.Ordinal);
        Assert.DoesNotContain("task 700", text, StringComparison.Ordinal);
        Assert.Equal(2, wide.GetArrayLength());
        Assert.Equal(1, bad.Exit);
    }

    [Fact]
    public async Task Pool_status_names_the_gate_step_and_its_minutes_of_a_running_slot()
    {
        using var repo = await AddProjectAsync();
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");
        var now = DateTimeOffset.UtcNow;
        state.Beat(Environment.ProcessId, now);
        state.SetSlot("7", "running", "slot 1", now.AddMinutes(-50));
        state.SetStage("7", PoolStages.Approve, 1, now.AddMinutes(-45));
        state.SetStep("7", new GateStepNote("test", now.AddMinutes(-42).AddSeconds(-5), 120));

        var text = (await Cli("pool", "status", "--project", "demo")).Out;
        var json = JsonDocument.Parse((await Cli("pool", "status", "--json", "--project", "demo")).Out).RootElement;

        Assert.Contains("[approve: test, 42 min (timeout 120 min)]", text, StringComparison.Ordinal);
        Assert.Equal("test", json.GetProperty("slots")[0].GetProperty("step").GetProperty("name").GetString());

        // ADR 0272: a task in the gate with pool.maxTasksInFlight holds no slot and is listed apart, after the slots.
        state.SetSlot("8", "running", "slot 1", now.AddMinutes(-40));
        state.SetStage("8", PoolStages.Approve, 1, now.AddMinutes(-30));
        state.SetSlotDetail("7", PoolSlot.GateDetail);
        var apart = (await Cli("pool", "status", "--project", "demo")).Out;
        Assert.Contains("In the gate, no slot (1):", apart, StringComparison.Ordinal);
        var lines = apart.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var heading = lines.FindIndex(l => l.StartsWith("In the gate, no slot", StringComparison.Ordinal));
        Assert.True(lines.FindIndex(l => l.StartsWith("8 ", StringComparison.Ordinal)) < heading);
        Assert.Equal(heading + 1, lines.FindIndex(l => l.StartsWith("7 ", StringComparison.Ordinal)));
        var gate = JsonDocument.Parse((await Cli("pool", "status", "--json", "--project", "demo")).Out).RootElement.GetProperty("slots");
        Assert.Contains(gate.EnumerateArray(), s => s.GetProperty("workItemId").GetString() == "7" && s.GetProperty("inGate").GetBoolean());
    }

    [Fact]
    public async Task Pool_status_names_the_sign_in_whose_plan_ended()
    {
        using var repo = await AddProjectAsync();
        var workspace = new Ws(WorkspacePath);
        new Autopilot.Core.Workspace.ClaudeSignIns(new Autopilot.Core.Workspace.WorkspaceSettings(workspace)).AddKeepingDefault("second", Path.Combine(WorkspacePath, "second"));
        new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace).MarkPlanEnded("second");

        var text = (await Cli("pool", "status", "--project", "demo")).Out;
        var json = JsonDocument.Parse((await Cli("pool", "status", "--json", "--project", "demo")).Out).RootElement;

        Assert.Contains("Claude sign-in \"second\": its plan ended or a payment is due. Pay or renew it; it is tried again after ", text, StringComparison.Ordinal);
        Assert.Equal("second", Assert.Single(json.GetProperty("plansEnded").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Pool_status_shows_how_long_a_task_held_back_for_memory_has_waited()
    {
        using var repo = await AddProjectAsync();
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");
        var now = DateTimeOffset.UtcNow;
        state.Beat(Environment.ProcessId, now);
        state.SetSlot("7", "running", "slot 1", now.AddMinutes(-50));
        state.SetSlot("8", "waiting", "machine busy: memory is over 80%", now.AddMinutes(-30));
        state.StartTaskIdle("8", TaskWaitKinds.Queued, now.AddMinutes(-30));

        var text = (await Cli("pool", "status", "--project", "demo")).Out;

        Assert.Matches(@"8\s+waiting\s+machine busy: memory is over 80%\s+\[waited 30 min\]", text);
    }

    [Fact]
    public async Task Pool_status_tells_a_pool_that_is_not_running_from_one_that_runs_with_no_work_and_gives_the_last_heartbeat()
    {
        using var repo = await AddProjectAsync();
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");

        var never = (await Cli("pool", "status", "--project", "demo")).Out;
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow);
        var idle = (await Cli("pool", "status", "--project", "demo")).Out;
        state.SetSlot("7", "running", "slot 1", DateTimeOffset.UtcNow);
        var busy = (await Cli("pool", "status", "--project", "demo")).Out;
        var json = JsonDocument.Parse((await Cli("pool", "status", "--json", "--project", "demo")).Out).RootElement.GetProperty("run");
        state.EndBeat(Environment.ProcessId);
        state.ClearSlots();
        var stopped = (await Cli("pool", "status", "--project", "demo")).Out;

        Assert.Contains("Pool run: not running, no heartbeat recorded.", never, StringComparison.Ordinal);
        Assert.Contains("Pool run: running with no work in a slot, last heartbeat ", idle, StringComparison.Ordinal);
        Assert.Contains("Pool run: running, last heartbeat ", busy, StringComparison.Ordinal);
        Assert.DoesNotContain("no work", busy, StringComparison.Ordinal);
        Assert.True(json.GetProperty("alive").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, json.GetProperty("lastHeartbeat").ValueKind);
        Assert.Contains("Pool run: not running, last heartbeat ", stopped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_status_shows_the_recorded_reason_next_to_interrupted()
    {
        using var repo = await AddProjectAsync();
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        state.Beat(4242, at);
        state.SetSlot("7", "running", "slot 1", at);
        state.NoteStop(4242, "stopped by an update (deploy)", at);

        var text = (await RunWithAsync(c => c with { IsProcessAlive = _ => false }, "pool", "status", "--project", "demo")).Out;

        Assert.Matches(@"7\s+interrupted\s+The run was interrupted: no sign of life since \d\d:\d\d \(stopped by an update \(deploy\)\)", text);
        Assert.Contains("Pool run: not running, last heartbeat ", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_pause_sets_a_person_pause_says_so_when_already_paused_and_resume_lifts_it()
    {
        using var repo = await AddProjectAsync();
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");

        var first = await Cli("pool", "pause", "--project", "demo");
        Assert.Equal(0, first.Exit);
        Assert.Contains("The pool is paused", first.Out, StringComparison.Ordinal);
        Assert.Equal("Paused by a person", state.CurrentPause()!.Reason);
        Assert.Null(state.CurrentPause()!.RetryAt);

        var second = await Cli("pool", "pause", "--project", "demo");
        Assert.Equal(0, second.Exit);
        Assert.Contains("already paused", second.Out, StringComparison.Ordinal);

        var resumed = await Cli("pool", "resume", "--project", "demo");
        Assert.Contains("no longer paused", resumed.Out, StringComparison.Ordinal);
        Assert.Null(state.CurrentPause());
    }

    [Fact]
    public async Task Schedule_set_takes_a_date_a_repeat_a_stop_time_and_a_limit()
    {
        using var repo = await AddProjectAsync();

        var plan = await Cli("schedule", "set", "--at", "2099-01-05 02:00", "--until", "06:00", "--limit", "8", "--unattended", "--project", "demo");
        Assert.Equal(0, plan.Exit);
        Assert.Contains("on 2099-01-05 at 02:00", plan.Out, StringComparison.Ordinal);
        Assert.Contains("Nothing was installed", plan.Out, StringComparison.Ordinal);
        Assert.Empty(_scheduler.Jobs);

        var installed = await Cli("schedule", "set", "--at", "2099-01-05 02:00", "--until", "06:00", "--limit", "8", "--unattended", "--yes", "--project", "demo");
        Assert.Contains("Installed", installed.Out, StringComparison.Ordinal);
        var command = _scheduler.Jobs["autopilot-demo"].Command;
        Assert.Contains("pool run --limit 8 --unattended --until 06:00 --only-on 2099-01-05 --scheduled", command, StringComparison.Ordinal);
        Assert.True(_scheduler.Jobs["autopilot-demo-catchup"].OnLogon);
        Assert.Contains("on 2099-01-05", (await Cli("schedule", "show", "--project", "demo")).Out, StringComparison.Ordinal);

        var weekly = await Cli("schedule", "set", "--at", "03:30", "--repeat", "mon,fri", "--yes", "--project", "demo");
        Assert.Equal(0, weekly.Exit);
        Assert.Equal("mon,fri", _scheduler.Jobs["autopilot-demo"].Repeat);
        Assert.Contains("mon,fri", (await Cli("schedule", "show", "--project", "demo")).Out, StringComparison.Ordinal);

        Assert.NotEqual(0, (await Cli("schedule", "set", "--at", "2020-01-01 02:00", "--yes", "--project", "demo")).Exit);
        Assert.NotEqual(0, (await Cli("schedule", "set", "--at", "02:00", "--repeat", "someday", "--yes", "--project", "demo")).Exit);

        // The weekly plan above can really be missed when the test runs on a Monday or Friday after 03:30,
        // so the catch-up check uses a plan whose only start is in the future.
        Assert.Equal(0, (await Cli("schedule", "set", "--at", "2099-01-05 02:00", "--yes", "--project", "demo")).Exit);
        Assert.Contains("No scheduled run was missed", (await Cli("schedule", "catch-up", "--project", "demo")).Out, StringComparison.Ordinal);
    }

    // ---------- ADR 0051: the integration branch is checked out in a person's folder ----------

    private async Task<(string Branch, string Folder)> CheckOutIntegrationBranchAsync(TestRepo repo)
    {
        var config = ConfigLoader.Load(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo"));
        var branch = (await Service(repo, config).EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        var folder = _temp.Combine("integ-merge2");
        await repo.GitAsync("worktree", "add", "--quiet", folder, branch);
        return (branch, folder);
    }

    [Fact]
    public async Task Pool_run_stops_at_once_when_the_integration_branch_is_checked_out_in_another_folder()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await Cli("pool", "add", "1", "--project", "demo")).Exit);
        var (branch, _) = await CheckOutIntegrationBranchAsync(repo);

        var result = await Cli("pool", "run", "--project", "demo");

        Assert.Equal(ExitCodes.Failure, result.Exit);
        Assert.Contains($"The integration branch {branch} is checked out in ", result.Err, StringComparison.Ordinal);
        Assert.Contains("integ-merge2", result.Err, StringComparison.Ordinal);
        Assert.Contains("Switch that folder to another branch, then try again.", result.Err, StringComparison.Ordinal);
        Assert.Equal(["1"], new PoolService(new Ws(WorkspacePath), "demo").List().Select(t => t.WorkItemId)); // no task was started
    }

    [Fact]
    public async Task Doctor_saves_the_time_and_the_failed_count_of_its_last_run_in_the_project_workspace()
    {
        using var repo = await AddProjectAsync();
        var workspace = new Ws(WorkspacePath);
        Assert.Null(Autopilot.Core.Workspace.DoctorLastRun.Load(workspace, "demo"));

        var run = await Cli("doctor", "--skip-build", "--project", "demo");

        var saved = Autopilot.Core.Workspace.DoctorLastRun.Load(workspace, "demo");
        Assert.NotNull(saved);
        Assert.Equal(run.Out.Split((char)10).Count(l => l.StartsWith("FAIL ", StringComparison.Ordinal)), saved.Failed);
    }

    [Fact]
    public async Task Doctor_fails_when_the_integration_branch_is_checked_out_in_another_folder_and_passes_for_a_detached_one()
    {
        using var repo = await AddProjectAsync();
        Assert.Contains("SKIP  integration branch: none yet", (await Cli("doctor", "--skip-build", "--project", "demo")).Out, StringComparison.Ordinal);
        var (branch, folder) = await CheckOutIntegrationBranchAsync(repo);

        var busy = await Cli("doctor", "--skip-build", "--project", "demo");

        Assert.Equal(ExitCodes.Failure, busy.Exit);
        Assert.Contains($"FAIL  integration branch: The integration branch {branch} is checked out in ", busy.Out, StringComparison.Ordinal);
        Assert.Contains("integ-merge2", busy.Out, StringComparison.Ordinal);

        // What the rule for people asks for: a detached checkout does not hold the branch.
        await repo.GitAsync("worktree", "remove", "--force", folder);
        await repo.GitAsync("worktree", "add", "--quiet", "--detach", folder, branch);
        Assert.Contains($"OK    integration branch: {branch}", (await Cli("doctor", "--skip-build", "--project", "demo")).Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_one_time_run_does_nothing_on_another_date()
    {
        using var repo = await AddProjectAsync();
        var result = await Cli("pool", "run", "--only-on", "2099-01-05", "--project", "demo");
        Assert.Equal(0, result.Exit);
        Assert.Contains("does nothing today", result.Out, StringComparison.Ordinal);
    }

    private sealed class ScriptLauncher(int? exit = null) : Autopilot.Core.Jobs.IJobLauncher
    {
        public List<(string Script, string Folder)> Scripts { get; } = [];

        public Action? OnLaunch { get; set; }

        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory) => throw new InvalidOperationException("no plain launch");

        public Autopilot.Core.Jobs.StartedScript LaunchScript(string script, string workingDirectory)
        {
            Scripts.Add((script, workingDirectory));
            OnLaunch?.Invoke();
            return new Autopilot.Core.Jobs.StartedScript(4242, _ => exit);
        }
    }

    private async Task<(TestRepo Repo, PoolStateStore State)> LimitPausedProjectAsync(string? startCommand, bool makeScript = true)
    {
        var repo = await AddProjectAsync();
        var folder = new Ws(WorkspacePath).ProjectFolder("demo");
        if (startCommand is not null)
        {
            var path = Path.Combine(folder, startCommand);
            if (makeScript)
            {
                File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
            }

            if (makeScript && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var settings = new ProjectSettingsService(repo.Root, folder);
            settings.Save(JsonNode("{ \"commands\": { \"build\": \"echo build\", \"test\": \"echo test\" }, \"writablePaths\": [\"src/**\"], \"pool\": { \"startCommand\": \"" + startCommand + "\" } }"));
        }

        _scheduler.Jobs[ScheduleService.ResumeJobName("demo")] = new ScheduledJob(ScheduleService.ResumeJobName("demo"), "06:00", "autopilot pool run --unattended --resume-limit");
        var state = new PoolStateStore(new Ws(WorkspacePath), "demo");
        state.Pause(Autopilot.Core.Evals.UsageLimit.Reason, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(-1));
        return (repo, state);
    }

    [Fact]
    public async Task The_resume_after_a_limit_starts_the_start_script_and_leaves_the_pause_and_the_job_to_its_run()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, state) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            var launcher = new ScriptLauncher();
            var result = await RunWithAsync(c => c with { JobLauncher = launcher, IsProcessAlive = _ => false }, "pool", "run", "--unattended", "--resume-limit", "--project", "demo");

            Assert.Equal(0, result.Exit);
            Assert.Contains("started by its start script", result.Out, StringComparison.Ordinal);
            var (script, folder) = Assert.Single(launcher.Scripts);
            Assert.EndsWith("start.sh", script, StringComparison.Ordinal);
            Assert.Equal(repo.Root, folder);
            Assert.Equal(Autopilot.Core.Evals.UsageLimit.Reason, state.CurrentPause()?.Reason);
            Assert.Contains(ScheduleService.ResumeJobName("demo"), _scheduler.Jobs.Keys);
            Assert.DoesNotContain("Done ", result.Out, StringComparison.Ordinal);
            Assert.DoesNotContain("Not passed to the script", result.Out, StringComparison.Ordinal);

            // The script's own pool run is not held by the passed pause and lifts it; the job then removes itself.
            var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }));
            var own = await PoolRunAsync(runner, "pool", "run", "--unattended", "--project", "demo");
            Assert.Contains("Done ", own.Out, StringComparison.Ordinal);
            Assert.Null(state.CurrentPause());

            Assert.Equal(0, (await ResumeAsync(launcher)).Exit);
            Assert.Single(launcher.Scripts);
            Assert.DoesNotContain(ScheduleService.ResumeJobName("demo"), _scheduler.Jobs.Keys);
        }
    }

    private Task<(int Exit, string Out, string Err)> ResumeAsync(ScriptLauncher launcher, params string[] more) =>
        RunWithAsync(c => c with { JobLauncher = launcher, IsProcessAlive = _ => false },
            ["pool", "run", "--unattended", "--resume-limit", "--project", "demo", .. more]);

    [Fact]
    public async Task The_resume_tries_the_start_script_again_when_it_died_before_its_pool_run()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, state) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            // Alive after the three seconds of the start check, dead later: no pool run ever begins.
            var launcher = new ScriptLauncher();
            await ResumeAsync(launcher);
            var nextDay = await ResumeAsync(launcher);

            Assert.Equal(0, nextDay.Exit);
            Assert.Equal(2, launcher.Scripts.Count);
            Assert.Equal(Autopilot.Core.Evals.UsageLimit.Reason, state.CurrentPause()?.Reason);
            Assert.Contains(ScheduleService.ResumeJobName("demo"), _scheduler.Jobs.Keys);
            Assert.Contains("led to no pool run", nextDay.Out, StringComparison.Ordinal);
            Assert.Contains("led to no pool run", Assert.Single(ScheduleInbox.StartFailures(new Ws(WorkspacePath).Root, "demo")).Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_resume_does_not_repeat_a_launch_whose_script_is_still_alive_a_day_later()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, _) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            new WorkspaceSettings(new Ws(WorkspacePath)).Set("pool.scriptStart.demo", "4242|" + DateTimeOffset.UtcNow.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            var launcher = new ScriptLauncher();
            var result = await RunWithAsync(c => c with { JobLauncher = launcher, IsProcessAlive = _ => true }, "pool", "run", "--unattended", "--resume-limit", "--project", "demo");

            Assert.Equal(0, result.Exit);
            Assert.Contains("No second pool run is started", result.Out, StringComparison.Ordinal);
            Assert.Empty(launcher.Scripts);
        }
    }

    [Fact]
    public async Task A_pause_of_a_person_set_while_the_resume_starts_keeps_its_reason_when_the_script_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, state) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            var launcher = new ScriptLauncher(exit: 7) { OnLaunch = () => state.PauseByPerson(DateTimeOffset.UtcNow, now: true) };
            var result = await ResumeAsync(launcher);

            Assert.Equal(1, result.Exit);
            Assert.Equal(PoolStateStore.PersonPauseNowReason, state.CurrentPause()?.Reason);
        }
    }

    [Fact]
    public async Task The_resume_starts_the_script_when_the_scheduler_refuses_to_remove_the_job()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, state) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            _scheduler.RemoveFails = true;
            var launcher = new ScriptLauncher();
            var result = await ResumeAsync(launcher);

            Assert.Equal(0, result.Exit);
            Assert.Single(launcher.Scripts);
            Assert.Equal(Autopilot.Core.Evals.UsageLimit.Reason, state.CurrentPause()?.Reason);
        }
    }

    [Fact]
    public async Task The_resume_with_a_refused_script_says_when_the_job_could_not_be_removed()
    {
        var (repo, state) = await LimitPausedProjectAsync("missing.sh", makeScript: false);
        using (repo)
        {
            _scheduler.RemoveFails = true;
            var result = await ResumeAsync(new ScriptLauncher());

            Assert.Equal(1, result.Exit);
            Assert.Contains("does not exist", result.Out, StringComparison.Ordinal);
            Assert.Contains("could not be removed (crontab is locked)", result.Err, StringComparison.Ordinal);
            Assert.True(PoolStateStore.IsHeldStart(state.CurrentPause()));
        }
    }

    [Fact]
    public async Task The_resume_holds_the_pool_when_the_script_fails_within_three_seconds()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, state) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            var launcher = new ScriptLauncher(exit: 7);
            var result = await ResumeAsync(launcher);

            Assert.Equal(1, result.Exit);
            Assert.Single(launcher.Scripts);
            Assert.Contains("exited with code 7", result.Out, StringComparison.Ordinal);
            Assert.True(PoolStateStore.IsHeldStart(state.CurrentPause()));
            Assert.DoesNotContain(ScheduleService.ResumeJobName("demo"), _scheduler.Jobs.Keys);
        }
    }

    [Fact]
    public async Task The_resume_changes_nothing_while_the_script_is_already_being_started()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, state) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            var launcher = new ScriptLauncher();
            await ResumeAsync(launcher);
            var second = await RunWithAsync(c => c with { JobLauncher = launcher, IsProcessAlive = _ => true }, "pool", "run", "--unattended", "--resume-limit", "--project", "demo");

            Assert.Equal(0, second.Exit);
            Assert.Contains("No second pool run is started", second.Out, StringComparison.Ordinal);
            Assert.Single(launcher.Scripts);
            Assert.Equal(Autopilot.Core.Evals.UsageLimit.Reason, state.CurrentPause()?.Reason);
            Assert.Contains(ScheduleService.ResumeJobName("demo"), _scheduler.Jobs.Keys);
        }
    }

    [Fact]
    public async Task The_resume_with_unreadable_settings_starts_nothing_and_leaves_the_reason_for_the_site()
    {
        var (repo, state) = await LimitPausedProjectAsync(null);
        using (repo)
        {
            var workspace = new Ws(WorkspacePath);
            var path = ConfigLoader.ConfigPath(workspace.ProjectFolder("demo"), workspace.ProjectFolder("demo"));
            var good = File.ReadAllText(path);
            File.WriteAllText(path, "{ \"pool\": ");
            var launcher = new ScriptLauncher();
            var result = await ResumeAsync(launcher);

            Assert.Equal(0, result.Exit);
            Assert.Contains("Nothing is started", result.Out, StringComparison.Ordinal);
            Assert.Empty(launcher.Scripts);
            Assert.Equal(Autopilot.Core.Evals.UsageLimit.Reason, state.CurrentPause()?.Reason);
            Assert.Contains(ScheduleService.ResumeJobName("demo"), _scheduler.Jobs.Keys);
            Assert.Contains("cannot be read", Assert.Single(ScheduleInbox.StartFailures(workspace.Root, "demo")).Detail, StringComparison.Ordinal);

            // The next run of the job with readable settings clears it.
            File.WriteAllText(path, good);
            await PoolRunAsync(new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() })),
                "pool", "run", "--unattended", "--resume-limit", "--project", "demo");
            Assert.Empty(ScheduleInbox.StartFailures(workspace.Root, "demo"));
        }
    }

    [Fact]
    public async Task The_resume_names_the_options_it_does_not_pass_to_the_script()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (repo, _) = await LimitPausedProjectAsync("start.sh");
        using (repo)
        {
            var result = await ResumeAsync(new ScriptLauncher(), "--limit", "3", "--until", "06:00", "--release", "none");

            Assert.Contains("Not passed to the script: --limit 3, --until 06:00, --release none", result.Out, StringComparison.Ordinal);
            Assert.Contains("pool run --unattended", result.Out, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_resume_with_a_refused_script_holds_the_pool_and_never_runs_it_plain()
    {
        var (repo, state) = await LimitPausedProjectAsync("missing.sh", makeScript: false);
        using (repo)
        {
            var launcher = new ScriptLauncher();
            var result = await RunWithAsync(c => c with { JobLauncher = launcher, IsProcessAlive = _ => false }, "pool", "run", "--unattended", "--resume-limit", "--project", "demo");

            Assert.NotEqual(0, result.Exit);
            Assert.Empty(launcher.Scripts);
            Assert.Contains("does not exist", result.Out, StringComparison.Ordinal);
            Assert.DoesNotContain("Done ", result.Out, StringComparison.Ordinal);
            Assert.StartsWith(PoolStateStore.HeldStartPrefix, state.CurrentPause()!.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_resume_without_a_start_script_runs_the_pool_and_says_it_has_no_earlier_environment()
    {
        var (repo, _) = await LimitPausedProjectAsync(null);
        using (repo)
        {
            var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }));
            var result = await PoolRunAsync(runner, "pool", "run", "--unattended", "--resume-limit", "--project", "demo");

            Assert.Contains("without the environment of the earlier run", result.Out, StringComparison.Ordinal);
            Assert.Contains("pool.startCommand", result.Out, StringComparison.Ordinal);
            Assert.Contains("Done ", result.Out, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_pool_run_saves_its_options_and_stop_time_and_a_run_the_lock_refuses_leaves_the_record_alone()
    {
        using var repo = await AddProjectAsync();
        var workspace = new Ws(WorkspacePath);
        var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }));
        var before = DateTimeOffset.UtcNow;

        var run = await PoolRunAsync(runner, "pool", "run", "--project", "demo", "--unattended", "--until", "06:00", "--limit", "3", "--release", "none");

        Assert.Equal(0, run.Exit);
        var saved = Autopilot.Core.Updates.PoolRunCommandStore.Load(workspace, "demo")!;
        Assert.Equal(["--unattended", "--limit", "3", "--until", "06:00", "--release", "none"], saved.Arguments.SkipWhile(a => a != "--unattended").ToList());
        Assert.NotNull(saved.Deadline);
        Assert.InRange(saved.Deadline.Value, before, DateTimeOffset.UtcNow.AddHours(25));
        Assert.Equal("06:00", TimeZoneInfo.ConvertTime(saved.Deadline.Value, TimeZoneInfo.Local).ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture));

        // Another run holds the project: the new one is refused and the record stays as it was.
        using var held = new ProjectRunLock(workspace, _ => true, () => 999).Acquire("demo", "pool run");
        var refused = await PoolRunAsync(runner, "pool", "run", "--project", "demo", "--limit", "9");
        Assert.NotEqual(0, refused.Exit);
        var after = Autopilot.Core.Updates.PoolRunCommandStore.Load(workspace, "demo")!;
        Assert.Equal(saved.Arguments, after.Arguments);
        Assert.Equal(saved.Deadline, after.Deadline);
        Assert.Equal(saved.Pid, after.Pid);
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private Task<(int Exit, string Out, string Err)> PoolRunAsync(FakeAgentRunner runner, params string[] args) =>
        RunWithAsync(c => c with
        {
            RunnerFactory = () => runner,
            WorktreeRoot = _temp.Combine("worktrees"),
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (input, _) => new GateDecision(GateOutcome.Passed, []),
        }, args);

    // Task 695: on CI a pool run sometimes exits 0 without the expected "Done N" line, and xUnit cuts the output in its
    // message. This prints the whole output and errors of the run, so the next failure shows why.
    private static void AssertDone(int count, (int Exit, string Out, string Err) run) =>
        Assert.True(run.Out.Contains($"Done {count},", StringComparison.Ordinal),
            $"Expected \"Done {count},\" in the pool run output.\n--- Out ---\n{run.Out}\n--- Err ---\n{run.Err}");

    private static AgentRunResult Implementing(AgentRunRequest request)
    {
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "a.cs"), "class A { int Add(int a, int b) => a + b; }\n");
        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "ATests.cs"), "// Add\n");
        return FakeAgentRunner.Answer(new { summary = "Added Add.", testsThatProveIt = new[] { "ATests.Add" }, doubts = Array.Empty<string>() });
    }

    [Fact]
    public async Task Pool_run_builds_on_the_integration_branch_and_leaves_the_base_branch_alone()
    {
        using var repo = await AddProjectAsync();
        var mainBefore = (await repo.GitAsync("rev-parse", "main")).Trim();
        await Cli("task", "add", "Add numbers", "--body", "Add(a, b) returns a + b.", "--project", "demo");
        await Cli("pool", "add", "1", "--project", "demo");
        var runner = new FakeAgentRunner((request, _) => request.Role switch
        {
            AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add works" }, risk = "low" }),
            AgentRole.Implementer => Implementing(request),
            _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
        });
        // The task has to be triaged first: this is what a person does before adding it to the pool.
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "1", "--project", "demo")).Exit);

        var run = await PoolRunAsync(runner, "pool", "run", "--project", "demo");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Integration branch: integration/", run.Out, StringComparison.Ordinal);
        AssertDone(1, run);
        var integration = (await Cli("pool", "integration", "--json", "--project", "demo")).Out;
        using var json = JsonDocument.Parse(integration);
        var branch = json.RootElement.GetProperty("branch").GetString()!;
        Assert.Equal("main", json.RootElement.GetProperty("baseBranch").GetString());
        Assert.Single(json.RootElement.GetProperty("merges").EnumerateArray());
        Assert.Contains("a + b", await repo.GitAsync("show", $"{branch}:src/a.cs"), StringComparison.Ordinal);
        Assert.Equal(mainBefore, (await repo.GitAsync("rev-parse", "main")).Trim());
    }

    [Fact]
    public async Task Pool_run_fetches_the_project_base_from_the_project_remote_before_the_integration_branch_is_cut()
    {
        using var repo = await AddProjectAsync();
        var bare = _temp.Combine("upstream.git");
        await GitClient.RunAsync(repo.Root, ["init", "--bare", bare]);
        await repo.GitAsync("remote", "add", "upstream", bare);
        await repo.GitAsync("push", "upstream", "main");
        // Another clone moves the remote's main on: the local main is now behind upstream/main and has no commit of its own.
        var other = _temp.Combine("other");
        await GitClient.RunAsync(repo.Root, ["clone", "-b", "main", bare, other]);
        File.WriteAllText(Path.Combine(other, "newer.txt"), "newer\n");
        await GitClient.RunAsync(other, ["add", "."]);
        await GitClient.RunAsync(other, ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "newer"]);
        var pushed = await GitClient.RunAsync(other, ["push", "origin", "HEAD:main"]);
        Assert.True(pushed.Succeeded, pushed.StandardError);
        var newest = (await GitClient.RunAsync(other, ["rev-parse", "HEAD"])).StandardOutput.Trim();
        new ProjectSettingsService(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo"))
            .Save(JsonNode("""{ "remote": "upstream", "commands": { "build": "echo build", "test": "echo test" }, "writablePaths": ["src/**", "tests/**"] }"""));
        var runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }));

        var run = await PoolRunAsync(runner, "pool", "run", "--project", "demo");

        Assert.Equal(0, run.Exit);
        Assert.Equal(newest, (await repo.GitAsync("rev-parse", "refs/remotes/upstream/main")).Trim());
        Assert.DoesNotContain("could not fetch", run.Out + run.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_triage_command_reads_the_current_head_of_the_integration_branch_not_the_base_branch()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Use the store", "--body", "Build on the Knowledge store.", "--project", "demo");
        var branch = (await Service(repo, Config()).EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        var seen = new List<bool>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            seen.Add(File.Exists(Path.Combine(request.WorkingDirectory, "src", "Store.cs")));
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
        });
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "1", "--project", "demo")).Exit);

        // A task is merged into the integration branch; main stays as it was.
        await TaskBranchAsync(repo, "autopilot/414", "src/Store.cs", "class Store {}\n");
        await repo.GitAsync("branch", "-f", branch, "autopilot/414");
        var again = await PoolRunAsync(runner, "triage", "1", "--project", "demo");

        Assert.Equal(0, again.Exit);
        Assert.Equal([false, true], seen);
    }

    // Root cause of item 509: the triage worktree is already rebuilt from a freshly resolved commit on every run, so
    // no refresh was missing. What was wrong is which branch the plain `triage` command (the one the web UI starts)
    // resolved: the base branch, not the integration branch. This test also covers the crashed-run leftover.
    [Fact]
    public async Task A_leftover_dirty_triage_worktree_does_not_block_the_next_triage_and_is_removed_after_it()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Use the store", "--body", "Build on the Knowledge store.", "--project", "demo");
        var branch = (await Service(repo, Config()).EnsureBranchAsync(DateTimeOffset.UtcNow, default))!;
        await TaskBranchAsync(repo, "autopilot/414", "src/Store.cs", "class Store {}\n");
        await repo.GitAsync("branch", "-f", branch, "autopilot/414");

        var leftover = _temp.Combine("worktrees", "@triage-1");
        await repo.GitAsync("worktree", "add", "--detach", leftover, "main");
        File.WriteAllText(Path.Combine(leftover, "dirty.txt"), "left by a crashed run");

        var seen = new List<bool>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            seen.Add(File.Exists(Path.Combine(request.WorkingDirectory, "src", "Store.cs")));
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
        });
        var result = await PoolRunAsync(runner, "triage", "1", "--project", "demo");

        Assert.Equal(0, result.Exit);
        Assert.Equal([true], seen);
        Assert.False(Directory.Exists(leftover));
    }

    [Fact]
    public async Task An_unattended_pool_run_lets_the_master_answer_a_question_and_goes_on()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Sort the list", "--body", "Sort the list. Ask which order.", "--project", "demo");
        await Cli("pool", "add", "1", "--project", "demo");
        var triaged = 0;
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (request.OutputJsonSchema?.Contains("reversible", StringComparison.Ordinal) == true)
            {
                return FakeAgentRunner.Answer(new { decide = true, option = 1, answer = "Sort by name.", reason = "It is the recommended option.", category = "other", reversible = true });
            }

            return request.Role switch
            {
                AgentRole.Triage when ++triaged == 1 => FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which order? Option 1: by name (recommended). Option 2: by date.", acceptanceCriteria = Array.Empty<string>(), risk = "low" }),
                AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear now.", acceptanceCriteria = new[] { "Sorted by name" }, risk = "low" }),
                AgentRole.Implementer => Implementing(request),
                _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            };
        });
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "1", "--project", "demo")).Exit);

        var run = await PoolRunAsync(runner, "pool", "run", "--unattended", "--project", "demo");

        Assert.Equal(0, run.Exit);
        AssertDone(1, run);
        var decisions = JsonDocument.Parse((await Cli("pool", "decisions", "--json", "--project", "demo")).Out).RootElement;
        var decision = Assert.Single(decisions.EnumerateArray());
        Assert.Equal("Sort by name.", decision.GetProperty("answer").GetString());
        var show = (await Cli("task", "show", "1", "--project", "demo")).Out;
        Assert.Contains("Answer: option 1 (pool master)", show, StringComparison.Ordinal);

        // A person undoes the decision: the answer leaves the task and the task is back in the pool.
        var id = decision.GetProperty("id").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, (await Cli("pool", "decisions", "revert", id, "--project", "demo")).Exit);
        Assert.DoesNotContain("(pool master)", (await Cli("task", "show", "1", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.Contains("1", (await Cli("pool", "list", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.Equal(1, (await Cli("pool", "decisions", "revert", id, "--project", "demo")).Exit);
    }

    // ---------- the master reviews Inbox questions of tasks outside the pool (#843) ----------

    [Fact]
    public async Task The_master_review_answers_a_safe_question_leaves_a_paid_one_and_undo_restores_the_question_without_the_pool()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Sort the list", "--body", "Sort the list.", "--project", "demo");
        await Cli("task", "add", "Buy a licence", "--body", "Buy a licence.", "--project", "demo");
        var calls = new List<string>();
        var triageRuns = new Dictionary<string, int>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (IsMasterRun(request))
            {
                var paid = request.Prompt.Contains("licence", StringComparison.OrdinalIgnoreCase);
                return FakeAgentRunner.Answer(new { decide = true, option = 1, answer = "Take option 1.", reason = "Easy to undo.", category = paid ? "paid" : "other", reversible = true });
            }

            var title = request.Prompt.Contains("licence", StringComparison.OrdinalIgnoreCase) ? "2" : "1";
            calls.Add(title);
            triageRuns[title] = triageRuns.GetValueOrDefault(title) + 1;
            return triageRuns[title] == 1
                ? FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which one? Option 1: by name (recommended). Option 2: by date.", acceptanceCriteria = Array.Empty<string>(), risk = "low" })
                : FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear now.", acceptanceCriteria = new[] { "Done" }, risk = "low" });
        });
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "1", "--project", "demo")).Exit);
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "2", "--project", "demo")).Exit);

        var review = await PoolRunAsync(runner, "pool", "master-review", "--project", "demo");

        Assert.Equal(0, review.Exit);
        var lines = review.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains(lines, l => l.StartsWith("#1 answered: ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("#2 left to you: ", StringComparison.Ordinal));
        Assert.Contains("The master answered 1, left 1 to you.", review.Out, StringComparison.Ordinal);
        Assert.Contains("Answer: option 1 (pool master)", (await Cli("task", "show", "1", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.DoesNotContain("(pool master)", (await Cli("task", "show", "2", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.DoesNotContain("1", (await Cli("pool", "list", "--project", "demo")).Out.Split('\n').Where(l => l.Trim().StartsWith("1", StringComparison.Ordinal)), StringComparer.Ordinal);
        var decisions = JsonDocument.Parse((await Cli("pool", "decisions", "--json", "--project", "demo")).Out).RootElement;
        var decision = Assert.Single(decisions.EnumerateArray());
        Assert.True(decision.GetProperty("outsidePool").GetBoolean());

        // Undo: the answer leaves the task, the question is back, and the pool and the parked list are untouched.
        var id = decision.GetProperty("id").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, (await Cli("pool", "decisions", "revert", id, "--project", "demo")).Exit);
        Assert.DoesNotContain("(pool master)", (await Cli("task", "show", "1", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.Contains("No task", (await Cli("pool", "list", "--project", "demo")).Out + "No task", StringComparison.Ordinal);
        Assert.Empty(new PoolStateStore(new Ws(WorkspacePath), "demo").Parked());
        Assert.Empty(new PoolService(new Ws(WorkspacePath), "demo").List());
    }

    [Fact]
    public async Task The_master_review_of_one_task_refuses_a_task_that_is_not_eligible_and_a_master_that_is_off_with_a_reason()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Sort the list", "--body", "Sort the list.", "--project", "demo");
        var runner = new FakeAgentRunner((request, _) => IsMasterRun(request)
            ? FakeAgentRunner.Answer(new { decide = true, option = 1, answer = "x", reason = "r", category = "other", reversible = true })
            : FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which one? Option 1: A (recommended). Option 2: B.", acceptanceCriteria = Array.Empty<string>(), risk = "low" }));
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "1", "--project", "demo")).Exit);
        Assert.Equal(0, (await Cli("pool", "add", "1", "--project", "demo")).Exit);

        var inPool = await PoolRunAsync(runner, "pool", "master-review", "--id", "1", "--project", "demo");
        Assert.NotEqual(0, inPool.Exit);
        Assert.Contains("in the pool", inPool.Err, StringComparison.Ordinal);

        Assert.Equal(0, (await Cli("pool", "settings", "--master", "false", "--project", "demo")).Exit);
        var off = await PoolRunAsync(runner, "pool", "master-review", "--project", "demo");
        Assert.NotEqual(0, off.Exit);
        Assert.Contains("pool master is off", off.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_review_while_one_runs_is_refused()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Sort the list", "--body", "Sort the list.", "--project", "demo");
        var runner = new FakeAgentRunner((request, _) => FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which one? Option 1: A (recommended). Option 2: B.", acceptanceCriteria = Array.Empty<string>(), risk = "low" }));
        Assert.Equal(0, (await PoolRunAsync(runner, "triage", "1", "--project", "demo")).Exit);
        Assert.True(new PoolStateStore(new Ws(WorkspacePath), "demo").Review(_ => true).TryBegin("other", 4242, 1, DateTimeOffset.UtcNow));

        var second = await PoolRunAsync(runner, "pool", "master-review", "--project", "demo");

        Assert.NotEqual(0, second.Exit);
        Assert.Contains("already runs", second.Err, StringComparison.Ordinal);
    }

    // ---------- an untriaged queue: the pool triages first and hands the verdict on ----------

    private static bool IsMasterRun(AgentRunRequest request) => request.OutputJsonSchema?.Contains("reversible", StringComparison.Ordinal) == true;

    /// <summary>The knowledge keeper runs after a pool run that merged tasks. It is not a pool step, so these tests answer it with no proposals and do not count it.</summary>
    private static bool IsKeeperRun(AgentRunRequest request) => request.OutputJsonSchema?.Contains("\"proposals\"", StringComparison.Ordinal) == true;

    private static AgentRunResult KeeperAnswer() => FakeAgentRunner.Answer(new { proposals = Array.Empty<object>() });

    private static AgentRunResult MasterAnswer() =>
        FakeAgentRunner.Answer(new { decide = true, option = 1, answer = "Sort by name.", reason = "It is the recommended option.", category = "other", reversible = true });

    /// <summary>
    /// Tells the two tasks apart by the task's own "Paths: src/ONE/**" line, never by a substring of the whole prompt: a prompt
    /// carries project context (for example the files merged so far), so after task ONE merged, task TWO's prompt could contain
    /// "ONE". TWO then wrote the same file as ONE, made no change and was parked, and the run printed "Done 1".
    /// </summary>
    private static string TaskMarker(AgentRunRequest request)
    {
        var match = System.Text.RegularExpressions.Regex.Match(request.Prompt, @"^Paths: src/(ONE|TWO)/\*\*\s*$", System.Text.RegularExpressions.RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value : throw new InvalidOperationException("The prompt has no Paths line of the test's tasks:\n" + request.Prompt);
    }

    /// <summary>Writes a file of its own per task, so two tasks never touch the same file.</summary>
    private static AgentRunResult ImplementingTask(AgentRunRequest request, string marker)
    {
        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "src", marker));
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", marker, "Work.cs"), $"class {marker}Work {{ }}\n");
        return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
    }

    private string Report() => File.ReadAllText(Path.Combine(new Ws(WorkspacePath).ProjectFolder("demo"), "POOL-REPORT.md"));

    [Fact]
    public async Task An_untriaged_task_that_needs_a_person_is_answered_by_the_master_and_implemented()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Sort the list", "--body", "Sort the list. Ask which order.", "--project", "demo");
        await Cli("pool", "add", "1", "--project", "demo");
        var triaged = 0;
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (IsMasterRun(request))
            {
                return MasterAnswer();
            }

            if (IsKeeperRun(request))
            {
                return KeeperAnswer();
            }

            return request.Role switch
            {
                AgentRole.Triage when Interlocked.Increment(ref triaged) == 1 => FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which order? Option 1: by name (recommended). Option 2: by date.", acceptanceCriteria = Array.Empty<string>(), risk = "low" }),
                AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear now.", acceptanceCriteria = new[] { "Sorted by name" }, risk = "low" }),
                AgentRole.Implementer => Implementing(request),
                _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            };
        });

        // No manual triage: the pool does it, and reads the stored result back.
        var run = await PoolRunAsync(runner, "pool", "run", "--unattended", "--project", "demo");

        Assert.Equal(0, run.Exit);
        AssertDone(1, run);
        Assert.Contains("parked 0", run.Out, StringComparison.Ordinal);
        Assert.Contains("Answer: option 1 (pool master)", (await Cli("task", "show", "1", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.Equal(2, triaged);
        Assert.Contains("Agent runs used: 4.", Report(), StringComparison.Ordinal); // triage, master, triage, implement

        // A scheduled run reads only the out folder, so the report is copied there, with what the keeper added.
        var copy = Path.Combine(ProjectPaths.OutFolder(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo")), "POOL-REPORT.md");
        Assert.True(File.Exists(copy));
        Assert.Equal(Report(), File.ReadAllText(copy));
    }

    [Fact]
    public async Task An_untriaged_agent_ready_task_is_triaged_once_and_implemented_without_the_master()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Add numbers", "--body", "Add(a, b) returns a + b.", "--project", "demo");
        await Cli("pool", "add", "1", "--project", "demo");
        var runner = new FakeAgentRunner((request, _) => IsMasterRun(request)
            ? throw new InvalidOperationException("The master must not be asked.")
            : IsKeeperRun(request) ? KeeperAnswer()
            : request.Role switch
            {
                AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add works" }, risk = "low" }),
                AgentRole.Implementer => Implementing(request),
                _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            });

        var run = await PoolRunAsync(runner, "pool", "run", "--unattended", "--project", "demo");

        Assert.Equal(0, run.Exit);
        AssertDone(1, run);
        Assert.Single(runner.Requests, r => r.Role == AgentRole.Triage && !IsMasterRun(r) && !IsKeeperRun(r));
        Assert.Contains("Agent runs used: 2.", Report(), StringComparison.Ordinal); // triage, implement
    }

    private const string AdrContent = "# 0001. Default changed\n\n## Status\nProposed\n\n## Date\n2026-12-01\n\n## Context\nA default moved.\n\n## Decision\nKeep the new default.\n\n## Consequences\nOld setups change.\n\n## Alternatives considered\nKeep the old default.\n";

    [Fact]
    public async Task A_pool_run_that_merged_a_task_starts_the_keeper_and_prints_and_reports_how_many_proposals_wait()
    {
        using var repo = await AddProjectAsync();
        await Cli("task", "add", "Add numbers", "--body", "Add(a, b) returns a + b.", "--project", "demo");
        await Cli("pool", "add", "1", "--project", "demo");
        var runner = new FakeAgentRunner((request, _) => IsKeeperRun(request)
            ? FakeAgentRunner.Answer(new
            {
                proposals = new object[]
                {
                    new { kind = "new-entry", path = "docs/knowledge/add.md", content = "# Add\n\nAdd works.", reason = "new behaviour", sources = new[] { "1" } },
                    new { kind = "new-entry", path = "docs/adr/0001-default-changed.md", content = AdrContent, reason = "a default changed", sources = new[] { "1" } },
                },
            })
            : request.Role switch
            {
                AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add works" }, risk = "low" }),
                AgentRole.Implementer => Implementing(request),
                _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            });

        var run = await PoolRunAsync(runner, "pool", "run", "--unattended", "--project", "demo");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        AssertDone(1, run);
        Assert.Single(runner.Requests, IsKeeperRun);
        Assert.Contains("2 knowledge proposal(s) wait for a person", run.Out, StringComparison.Ordinal);
        Assert.Contains("2 knowledge proposal(s) wait for a person", Report(), StringComparison.Ordinal);
        var waiting = new Autopilot.Core.Knowledge.KbProposalStore(new Ws(WorkspacePath), "demo").List(Autopilot.Core.Knowledge.KbProposalStatus.Pending);
        Assert.Contains(waiting, p => p.TargetPath == "docs/adr/0001-default-changed.md" && p.SourceTaskIds.SequenceEqual(["1"]));
        Assert.False(File.Exists(Path.Combine(repo.Root, "docs", "adr", "0001-default-changed.md")));
        Assert.False(File.Exists(Path.Combine(repo.Root, "docs", "knowledge", "add.md")));
    }

    [Fact]
    public async Task A_pool_run_that_merged_nothing_does_not_start_the_keeper()
    {
        using var repo = await AddProjectAsync();
        var runner = new FakeAgentRunner((request, _) => IsKeeperRun(request)
            ? throw new InvalidOperationException("The keeper must not run when nothing was merged.")
            : FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }));

        var run = await PoolRunAsync(runner, "pool", "run", "--unattended", "--project", "demo");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        AssertDone(0, run);
        Assert.DoesNotContain(runner.Requests, IsKeeperRun);
        Assert.DoesNotContain("knowledge proposal", run.Out, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Knowledge keeper", run.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_untriaged_tasks_run_together_and_each_triage_counts_as_one_agent_run()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await Cli("pool", "settings", "--concurrency", "2", "--max-agent-runs", "8", "--unattended", "true", "--project", "demo")).Exit);
        await Cli("task", "add", "First", "--body", "ONE needs an order.\nPaths: src/ONE/**", "--project", "demo");
        await Cli("task", "add", "Second", "--body", "TWO is easy.\nPaths: src/TWO/**", "--project", "demo");
        await Cli("pool", "add", "1", "--project", "demo");
        await Cli("pool", "add", "2", "--project", "demo");
        var triagedOne = 0;
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (IsMasterRun(request))
            {
                return MasterAnswer();
            }

            if (IsKeeperRun(request))
            {
                return KeeperAnswer();
            }

            return request.Role switch
            {
                AgentRole.Triage when TaskMarker(request) == "ONE" && Interlocked.Increment(ref triagedOne) == 1 => FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which order? Option 1: by name (recommended). Option 2: by date.", acceptanceCriteria = Array.Empty<string>(), risk = "low" }),
                AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Works" }, risk = "low" }),
                AgentRole.Implementer => ImplementingTask(request, TaskMarker(request)),
                _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            };
        });

        var run = await PoolRunAsync(runner, "pool", "run", "--project", "demo");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        AssertDone(2, run);
        Assert.Contains("parked 0", run.Out, StringComparison.Ordinal);
        Assert.Equal(3, runner.Requests.Count(r => r.Role == AgentRole.Triage && !IsMasterRun(r) && !IsKeeperRun(r)));
        Assert.Contains("Answer: option 1 (pool master)", (await Cli("task", "show", "1", "--project", "demo")).Out, StringComparison.Ordinal);
        Assert.Contains("Agent runs used: 6.", Report(), StringComparison.Ordinal); // task 1: 4, task 2: 2
    }

    private sealed class FakeSchedulerForPool : IScheduler
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public bool RemoveFails { get; set; }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) =>
            RemoveFails ? throw new WorkspaceException("crontab is locked") : Task.FromResult(Jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.ContainsKey(name));
    }
}
