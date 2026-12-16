using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// Task 804 (ADR 0102): a pool run covers one release, fixed when it starts. Releases A and B: a run for B takes only the
/// tasks of B and builds on B's own integration branch, cut from B's branch. Tasks without a release are the group "none".
/// </summary>
public sealed class ReleaseRunTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _started = [];

    private static readonly ReleasesConfig Releases = new()
    {
        Items =
        [
            new ReleaseConfig { Name = "A", Branch = "release/a", State = ReleaseStates.Current },
            new ReleaseConfig { Name = "B", Branch = "release/b" },
        ],
    };

    // Tasks 1 and 2 belong to A, 3 and 4 to B, 5 has no release.
    private static readonly Dictionary<string, string?> ReleaseOfTask = new() { ["1"] = "A", ["2"] = "A", ["3"] = "B", ["4"] = "B", ["5"] = null };

    public ReleaseRunTests()
    {
        _workspace = new Ws(Path.Combine(_dir, "ws"));
        _pool = new PoolService(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 1; attempt <= 5 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 * attempt); // pause-allowed: retry while Windows lets go of a temporary folder
            }
        }
    }

    private readonly FakeTasks _tasks = new();

    private Task<PoolRunResult> RunAsync(string? release, Action<string>? onStart = null, PoolRunEventStore? events = null) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (_started) { _started.Add(id); }
                onStart?.Invoke(id);
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = false, Concurrency = 1 },
                Master = new FakeMaster(),
                Tasks = _tasks,
                State = new PoolStateStore(_workspace, "demo"),
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
                Jitter = () => 0,
                Release = release,
                Events = events,
                ReleaseOf = (id, _) => Task.FromResult(ReleaseOfTask.GetValueOrDefault(id)),
            }).RunAsync(null, Path.Combine(_dir, "report"), CancellationToken.None).NotCrashedAsync();

    private void AddAll()
    {
        foreach (var id in ReleaseOfTask.Keys)
        {
            _pool.Add(id);
        }
    }

    private IReadOnlyList<string> Queued => [.. _pool.List().Select(e => e.WorkItemId).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_run_for_release_B_takes_only_the_tasks_of_B()
    {
        AddAll();

        await RunAsync("B");

        Assert.Equal(["3", "4"], _started.Order(StringComparer.Ordinal));
        Assert.Equal(["1", "2", "5"], Queued); // the others stay in the pool for their own run
    }

    [Fact]
    public async Task A_task_that_depends_on_a_queued_task_of_another_release_waits_in_the_pool()
    {
        AddAll();
        // 3 (B) depends on 1 (A), and 4 (B) depends on 3: neither starts, and neither is parked as a cycle.
        _tasks.Infos["3"] = new PoolTaskInfo("3", "three", ["src/3/**"], ["1"]);
        _tasks.Infos["4"] = new PoolTaskInfo("4", "four", ["src/4/**"], ["3"]);

        await RunAsync("B");

        Assert.Empty(_started);
        Assert.Equal(["1", "2", "3", "4", "5"], Queued);
        var state = new PoolStateStore(_workspace, "demo");
        Assert.Empty(state.Parked());
    }

    [Fact]
    public async Task A_run_for_none_takes_only_the_tasks_without_a_release()
    {
        AddAll();

        await RunAsync(ReleaseCatalog.None);

        Assert.Equal(["5"], _started);
        Assert.Equal(["1", "2", "3", "4"], Queued);
    }

    [Fact]
    public async Task A_run_without_a_scope_takes_every_task_as_before()
    {
        AddAll();

        await RunAsync(null);

        Assert.Equal(["1", "2", "3", "4", "5"], _started.Order(StringComparer.Ordinal));
        Assert.Empty(Queued);
    }

    [Fact]
    public async Task The_release_is_fixed_when_the_run_starts_and_a_later_selection_changes_nothing()
    {
        AddAll();
        // The header selector is outside the run: whatever it says while the run works, the run keeps its release.
        var selector = "B";
        var scope = selector;
        selector = "A";

        await RunAsync(scope, onStart: _ => selector = "all");

        Assert.Equal("all", selector);
        Assert.Equal(["3", "4"], _started.Order(StringComparer.Ordinal));
        Assert.Equal(["1", "2", "5"], Queued);
    }

    [Theory]
    [InlineData(null, "A")]
    [InlineData("b", "B")]
    [InlineData("None", "none")]
    public void The_scope_of_a_run_is_the_requested_release_or_the_current_one(string? requested, string expected)
    {
        Assert.True(new ReleaseCatalog(Releases).TryRunScope(requested, out var scope));
        Assert.Equal(expected, scope);
    }

    [Fact]
    public void Without_releases_or_a_current_one_the_default_scope_is_empty_or_none()
    {
        Assert.True(new ReleaseCatalog(new ReleasesConfig()).TryRunScope(null, out var without));
        Assert.Null(without);
        var upcoming = new ReleasesConfig { Items = [new ReleaseConfig { Name = "B", Branch = "release/b" }] };
        Assert.True(new ReleaseCatalog(upcoming).TryRunScope(null, out var noCurrent));
        Assert.Equal(ReleaseCatalog.None, noCurrent);
        Assert.False(new ReleaseCatalog(upcoming).TryRunScope("C", out _));
    }

    [Fact]
    public async Task The_run_records_its_release()
    {
        var events = new PoolRunEventStore(_workspace, "demo");
        _pool.Add("3");

        await RunAsync("B", events: events);

        Assert.Equal("B", events.LatestRunRelease());
    }

    private async Task<string> GitAsync(string folder, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, folder);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput.Trim();
    }

    [Fact]
    public async Task The_integration_branch_of_release_B_starts_at_the_branch_of_B()
    {
        var root = Path.Combine(_dir, "repo");
        Directory.CreateDirectory(root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "core.longpaths", "true"], ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(root, args);
        }

        var git = new GitClient(root);
        File.WriteAllText(Path.Combine(root, "base.txt"), "base\n");
        await git.CommitAllAsync(root, "initial");
        foreach (var name in new[] { "a", "b" })
        {
            await GitAsync(root, "checkout", "--quiet", "-b", "release/" + name, "main");
            File.WriteAllText(Path.Combine(root, name + ".txt"), name + "\n");
            await git.CommitAllAsync(root, "release " + name);
        }

        await GitAsync(root, "checkout", "--quiet", "main");
        var config = new AutopilotConfig
        {
            Releases = Releases,
            Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true } },
        };
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var worktrees = Path.Combine(_dir, "wt");
        IntegrationService For(string? name, string? branch) =>
            new(_workspace, "demo", git, config, worktrees, (_, _) => Task.FromResult((true, string.Empty)), name, branch);

        var forB = For("B", "release/b");
        var branchB = await forB.EnsureBranchAsync(now, CancellationToken.None);
        var forA = For("A", "release/a");
        var branchA = await forA.EnsureBranchAsync(now, CancellationToken.None);
        var project = For(null, null);
        var projectBranch = await project.EnsureBranchAsync(now, CancellationToken.None);

        Assert.Equal(IntegrationService.ReleaseBranchName("B", now), branchB);
        Assert.StartsWith("integration/", branchB, StringComparison.Ordinal);
        Assert.EndsWith("-release-B", branchB, StringComparison.Ordinal);
        Assert.Equal(await git.GetCommitAsync("release/b", CancellationToken.None), await git.GetCommitAsync(branchB!, CancellationToken.None));
        Assert.Equal(await git.GetCommitAsync("release/a", CancellationToken.None), await git.GetCommitAsync(branchA!, CancellationToken.None));
        Assert.NotEqual(branchA, branchB);

        // The three branches are kept apart: each service finds only its own, and the project-level row is its own.
        Assert.Equal(branchB, forB.CurrentBranch());
        Assert.Equal(branchA, forA.CurrentBranch());
        Assert.Equal(projectBranch, project.CurrentBranch());
        Assert.Equal(projectBranch, IntegrationService.StoredBranch(_workspace, "demo"));
        Assert.Equal("release/b", forB.Info().BaseBranch);
        Assert.Equal("main", project.Info().BaseBranch);
        Assert.Equal(await git.GetCommitAsync("main", CancellationToken.None), await git.GetCommitAsync(projectBranch!, CancellationToken.None));

        // A task branch of the run starts from B's integration branch, so it holds B's file and not A's.
        await GitAsync(root, "branch", "autopilot/3", branchB!);
        Assert.True(await git.IsAncestorAsync("release/b", "autopilot/3", CancellationToken.None));
        Assert.False(await git.IsAncestorAsync("release/a", "autopilot/3", CancellationToken.None));
    }

    [Fact]
    public async Task The_final_pr_of_release_B_is_opened_and_recorded_and_its_work_is_not_carried_to_the_project_branch()
    {
        var root = Path.Combine(_dir, "repo3");
        Directory.CreateDirectory(root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "core.longpaths", "true"], ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(root, args);
        }

        var git = new GitClient(root);
        File.WriteAllText(Path.Combine(root, "base.txt"), "base\n");
        await git.CommitAllAsync(root, "initial");
        await GitAsync(root, "branch", "release/b", "main");
        var config = new AutopilotConfig { Releases = Releases, Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true } } };
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var worktrees = Path.Combine(_dir, "wt3");
        var forB = new IntegrationService(_workspace, "demo", git, config, worktrees, (_, _) => Task.FromResult((true, string.Empty)), "B", "release/b");
        var branch = await forB.EnsureBranchAsync(now, CancellationToken.None);
        await GitAsync(root, "checkout", "--quiet", "-b", "autopilot/3", branch!);
        File.WriteAllText(Path.Combine(root, "three.txt"), "3\n");
        await git.CommitAllAsync(root, "task 3");
        await GitAsync(root, "checkout", "--quiet", "main");
        Assert.True((await forB.MergeAsync("3", "autopilot/3", CancellationToken.None)).Merged);

        var commands = new List<IReadOnlyList<string>>();
        var person = IntegrationService.ForRelease(_workspace, "demo", git, config, worktrees, "b")!;
        var url = await person.OpenFinalPrAsync((_, args, _) =>
        {
            commands.Add(args);
            return Task.FromResult(new ProcessResult(0, "https://example.test/pr/1\n", string.Empty, string.Empty, false, TimeSpan.Zero));
        }, CancellationToken.None);

        var create = commands[^1].ToList();
        Assert.Equal("release/b", create[create.IndexOf("--base") + 1]);
        Assert.Equal(branch, create[create.IndexOf("--head") + 1]);
        Assert.Equal(url, forB.Info().FinalPrUrl);
        Assert.Null(IntegrationService.StoredBranch(_workspace, "demo"));

        var project = new IntegrationService(_workspace, "demo", git, config, worktrees, (_, _) => Task.FromResult((true, string.Empty)));
        var projectBranch = await project.EnsureBranchAsync(now, CancellationToken.None);

        Assert.Empty(project.LastCarry.Carried);
        Assert.False(await git.IsAncestorAsync("autopilot/3", projectBranch!, CancellationToken.None));
        Assert.Null(IntegrationService.ForRelease(_workspace, "demo", git, config, worktrees, "C"));
    }

    [Theory]
    [InlineData("M", "main")]
    [InlineData("O", " origin/main ")]
    [InlineData("D", "release/b")]
    public async Task The_final_pr_of_a_release_is_refused_for_the_main_branch_or_another_releases_branch(string name, string branch)
    {
        var config = new AutopilotConfig
        {
            Releases = new ReleasesConfig { Items = [.. Releases.Items, new ReleaseConfig { Name = name, Branch = branch }] },
        };
        var service = IntegrationService.ForRelease(_workspace, "demo", new GitClient(_dir), config, Path.Combine(_dir, "wt4"), name)!;
        var commands = new List<string>();
        Task<ProcessResult> Run(string file, IReadOnlyList<string> args, CancellationToken ct)
        {
            commands.Add(file);
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
        }

        Assert.True(service.IsReleaseScoped);
        await Assert.ThrowsAsync<GitException>(() => service.OpenFinalPrAsync(Run, CancellationToken.None));
        await Assert.ThrowsAsync<GitException>(() => service.MergeFinalPrAsync(Run, CancellationToken.None));
        Assert.Empty(commands);
    }

    [Theory]
    [InlineData("version 2 final")]
    [InlineData("team/v2//x/")]
    [InlineData("1..2...3")]
    [InlineData("a~b^c:d")]
    [InlineData("Überraschung-é")]
    [InlineData("v1.lock")]
    [InlineData("v1.lock.lock.")]
    [InlineData(".hidden@{1}")]
    public async Task The_branch_name_of_any_release_name_is_accepted_by_git(string name)
    {
        Directory.CreateDirectory(_dir);

        await GitAsync(_dir, "check-ref-format", "--branch", IntegrationService.ReleaseBranchName(name, _clock.GetUtcNow()));
    }

    [Theory]
    [InlineData("///")]
    [InlineData("...")]
    public void A_release_name_with_nothing_safe_in_it_gets_the_fallback(string name) =>
        Assert.EndsWith("-release-release", IntegrationService.ReleaseBranchName(name, _clock.GetUtcNow()), StringComparison.Ordinal);

    [Fact]
    public void A_workspace_with_only_the_old_integration_row_keeps_it_as_the_branch_without_a_release()
    {
        using (var connection = _workspace.Open())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO pool_integration (project_key, branch, base_branch, created_at) VALUES ('demo', 'integration/old', 'main', '2026-12-01T00:00:00Z')";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'pool_integration_release' AND 0 = (SELECT COUNT(*) FROM pool_integration_release)";
            Assert.Equal(1L, command.ExecuteScalar());
        }

        foreach (var name in new[] { null, "none" })
        {
            var service = IntegrationService.ForRelease(_workspace, "demo", new GitClient(_dir), new AutopilotConfig(), Path.Combine(_dir, "wt5"), name)!;
            Assert.False(service.IsReleaseScoped);
            Assert.Equal("integration/old", service.CurrentBranch());
        }
    }

    [Fact]
    public async Task A_second_start_reuses_the_stored_branch_of_the_release()
    {
        var root = Path.Combine(_dir, "repo2");
        Directory.CreateDirectory(root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(root, args);
        }

        var git = new GitClient(root);
        File.WriteAllText(Path.Combine(root, "base.txt"), "base\n");
        await git.CommitAllAsync(root, "initial");
        await GitAsync(root, "branch", "release/b", "main");
        var config = new AutopilotConfig { Releases = Releases, Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true } } };
        IntegrationService For() => new(_workspace, "demo", git, config, Path.Combine(_dir, "wt2"), null, "B", "release/b");

        var first = await For().EnsureBranchAsync(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero), CancellationToken.None);
        var second = await For().EnsureBranchAsync(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero), CancellationToken.None);

        Assert.Equal(first, second);
    }
}
