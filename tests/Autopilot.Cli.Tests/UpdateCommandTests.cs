using System.Net;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot update</c> and <c>autopilot update --check</c> against a fake commits feed and a fake git and dotnet.</summary>
public sealed class UpdateCommandTests : IDisposable
{
    private const string VersionsUrl = "https://feed.test/nuget/autopilot/index.json";
    private const string HeadUrl = "https://feed.test/commits/main";
    private const string Head = "9f8e7d6c5b4a39281706f5e4d3c2b1a098765432";

    private readonly TempFolder _temp = new();
    private readonly Feed _feed = new();
    private readonly List<string[]> _runs = [];
    private string _dirty = string.Empty;
    private string _untracked = string.Empty;
    private string _incoming = string.Empty;
    private readonly HashSet<int> _alive = [];
    private readonly List<(string File, string[] Args)> _launched = [];

    public UpdateCommandTests() => Directory.CreateDirectory(_temp.Combine("clone", ".git"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class Feed : HttpMessageHandler
    {
        public bool Offline { get; set; }

        public bool SameCommit { get; set; }

        /// <summary>The versions the package feed lists. Null means it has none (404).</summary>
        public string? Versions { get; set; }

        public int Requests { get; private set; }

        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Urls.Add(request.RequestUri!.ToString());
            if (Offline)
            {
                throw new HttpRequestException("offline");
            }

            if (request.RequestUri!.ToString() == VersionsUrl)
            {
                return Task.FromResult(Versions is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"versions\":[" + Versions + "]}") });
            }

            var json = request.RequestUri!.ToString() == HeadUrl
                ? "{\"sha\":\"" + (SameCommit ? "abc1234def5678" : Head) + "\",\"commit\":{\"message\":\"fix: third\"}}"
                : "{\"status\":\"ahead\",\"ahead_by\":2,\"commits\":[{\"sha\":\"1111111aaaa\",\"commit\":{\"message\":\"feat: first\"}},{\"sha\":\"" + Head + "\",\"commit\":{\"message\":\"fix: third\"}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class Launcher(UpdateCommandTests owner) : IJobLauncher
    {
        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
        {
            owner._launched.Add((fileName, [.. arguments]));
            return 77;
        }
    }

    private sealed class Runner(UpdateCommandTests owner) : IUpdateRunner
    {
        public Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
        {
            string[] call = [file, .. arguments];
            owner._runs.Add(call);
            return Task.FromResult(call switch
            {
                ["git", "status", ..] => new RunOutcome(0, string.Join('\n', owner._dirty.Split('\n').Where(l => !l.StartsWith("??", StringComparison.Ordinal)))),
                ["git", "ls-files", ..] => new RunOutcome(0, owner._untracked),
                ["git", "diff", ..] => new RunOutcome(0, owner._incoming),
                ["git", "rev-parse", ..] => new RunOutcome(0, "main\n"),
                ["git", "rev-list", ..] => new RunOutcome(0, "55\n"),
                _ => new RunOutcome(0, "ok"),
            });
        }
    }

    private string _number = "0.9.0";
    private ScheduledProgramCliTests.FakeReadingScheduler? _scheduler;
    private (string File, IReadOnlyList<string> Arguments)? _program;

    private async Task<(int Exit, string Out)> RunAsync(bool globalTool, params string[] args) => await RunAsync(globalTool, UpdateSource.Clone, args);

    private async Task<(int Exit, string Out)> RunAsync(bool globalTool, UpdateSource source, params string[] args)
    {
        var tools = _temp.Combine("tools");
        var output = new StringWriter();
        var context = new CliContext(TextReader.Null, output, new StringWriter())
        {
            DoctorChecksTools = false,
            IsProcessAlive = _alive.Contains,
            JobLauncher = new Launcher(this),
            Scheduler = _scheduler,
            Program = _program,
            ProgramVersionRun = (exe, _) => Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, exe == "oldcopy" ? "0.1.0\n" : "0.9.0-main.55\n", string.Empty, string.Empty, false, TimeSpan.Zero)),
            FileExists = _ => true,
            Updates = new UpdateOptions
            {
                Current = new AppVersion(_number, "abc1234"),
                Source = source,
                Packages = new PackageFeedOptions { VersionsUrl = VersionsUrl },
                Feed = new CommitFeedOptions { HeadUrl = HeadUrl, CompareUrl = "https://feed.test/compare/{base}...{head}", CompareWebUrl = "https://feed.test/web/{base}...{head}" },
                Http = new HttpClient(_feed),
                Runner = new Runner(this),
                ToolsFolder = tools,
                ProcessPath = globalTool ? Path.Combine(tools, "autopilot") : _temp.Combine("elsewhere", "autopilot"),
                BuiltFrom = _temp.Combine("clone"),
                RunsInPlace = true,
                IsProcessAlive = _alive.Contains,
            },
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString());
    }

    [Fact]
    public async Task Check_reports_the_commits_behind_main_and_installs_nothing()
    {
        var (exit, output) = await RunAsync(true, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("Autopilot 0.9.0 (abc1234)", output, StringComparison.Ordinal);
        Assert.Contains("2 commits behind main (9f8e7d6)", output, StringComparison.Ordinal);
        Assert.Contains("  9f8e7d6 fix: third", output, StringComparison.Ordinal);
        Assert.True(output.IndexOf("fix: third", StringComparison.Ordinal) < output.IndexOf("feat: first", StringComparison.Ordinal));
        Assert.Empty(_runs);
        Assert.False(Directory.Exists(_temp.Combine("ws", "updates", "0.9.0-main.55")));
    }

    [Fact]
    public async Task Check_says_so_when_the_commit_is_the_head_of_main()
    {
        _feed.SameCommit = true;

        var (exit, output) = await RunAsync(true, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("This is the latest commit of main.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_offline_is_a_quiet_note_and_exit_zero()
    {
        _feed.Offline = true;

        var (exit, output) = await RunAsync(true, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("Could not reach GitHub", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_pulls_packs_and_runs_dotnet_tool_update()
    {
        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(0, exit);
        Assert.Contains("Autopilot 0.9.0-main.55 is installed", output, StringComparison.Ordinal);
        var folder = _temp.Combine("ws", "updates", "0.9.0-main.55");
        Assert.Contains(_runs, r => r is ["git", "pull", "--ff-only", "origin", "main"]);
        Assert.Contains(_runs, r => r.SequenceEqual(["dotnet", "tool", "update", "--global", "Autopilot", "--version", "0.9.0-main.55", "--add-source", folder, "--allow-downgrade"]));
    }


    [Fact]
    public async Task Update_lists_scheduled_jobs_that_still_start_an_older_copy_and_does_not_rewrite_them()
    {
        _scheduler = new ScheduledProgramCliTests.FakeReadingScheduler();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        _program = ("oldcopy", []);
        Assert.Equal(0, (await RunAsync(true, "project", "add", "demo", "--repo", repo.Root)).Exit);
        Assert.Equal(0, (await RunAsync(true, "schedule", "add", "--id", "hello", "--name", "Hello", "--at", "23:59", "--prompt", "x", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync(true, "schedule", "on", "hello", "--project", "demo")).Exit);
        var before = _scheduler.Jobs["Autopilot demo schedule hello"].Command;
        _program = ("newinstall", []);

        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(0, exit);
        Assert.Contains("1 scheduled job(s) do not start the Autopilot you just installed", output, StringComparison.Ordinal);
        Assert.Contains("Autopilot demo schedule hello", output, StringComparison.Ordinal);
        Assert.Contains("autopilot schedule on hello --project demo", output, StringComparison.Ordinal);
        Assert.Equal(before, _scheduler.Jobs["Autopilot demo schedule hello"].Command);
    }
    [Fact]
    public async Task Update_of_a_clone_with_local_changes_is_refused()
    {
        _dirty = " M src/File.cs\n";

        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(1, exit);
        Assert.Contains("local changes", output, StringComparison.Ordinal);
        Assert.Contains("git pull --ff-only origin main", output, StringComparison.Ordinal);
        Assert.DoesNotContain(_runs, r => r[1] == "pull");
    }

    [Fact]
    public async Task Update_of_a_copy_that_is_not_a_global_tool_prints_the_commands()
    {
        var (exit, output) = await RunAsync(false, "update");

        Assert.Equal(1, exit);
        Assert.Contains("dotnet pack src/Autopilot.Cli -c Release -o artifacts", output, StringComparison.Ordinal);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task The_clone_option_is_remembered_in_the_workspace()
    {
        var other = _temp.Combine("other");
        Directory.CreateDirectory(Path.Combine(other, ".git"));

        await RunAsync(true, "update", "--check", "--clone", other);
        var (exit, _) = await RunAsync(true, "update");

        Assert.Equal(0, exit);
        Assert.Contains(_runs, r => r[0] == "git" && r[1] == "pull");
    }

    // ---------- the package feed (the default) ----------

    [Fact]
    public async Task Check_reports_a_newer_release_on_the_feed_and_installs_nothing()
    {
        _feed.Versions = "\"0.9.0\",\"1.0.0\",\"1.1.0-rc.1\"";

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("Release 1.0.0 is available", output, StringComparison.Ordinal);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task Check_says_so_when_this_is_the_newest_release()
    {
        _feed.Versions = "\"0.9.0\"";

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("This is the latest release (0.9.0).", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_installs_from_the_feed_by_default_and_never_touches_git()
    {
        _feed.Versions = "\"1.0.0\"";

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update");

        Assert.Equal(0, exit);
        Assert.Contains("The newest release of Autopilot is installed", output, StringComparison.Ordinal);
        Assert.Equal([["dotnet", "tool", "update", "--global", "Autopilot", "--add-source", "https://api.nuget.org/v3/index.json"]], _runs);
    }

    [Fact]
    public async Task The_from_clone_flag_builds_from_the_clone_even_when_the_feed_is_the_default()
    {
        _feed.Versions = "\"1.0.0\"";

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update", "--from-clone");

        Assert.Equal(0, exit);
        Assert.Contains("Autopilot 0.9.0-main.55 is installed", output, StringComparison.Ordinal);
        Assert.Contains(_runs, r => r is ["git", "pull", "--ff-only", "origin", "main"]);
        Assert.Contains(_runs, r => r is ["dotnet", "pack", ..]);
    }

    [Fact]
    public async Task Update_with_no_release_on_the_feed_says_so_and_changes_nothing()
    {
        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update");

        Assert.Equal(0, exit);
        Assert.Contains("Could not reach NuGet.org", output, StringComparison.Ordinal);
        Assert.Empty(_runs);
    }

    // ---------- the one source rule (issue 670) ----------

    [Fact]
    public async Task A_clone_build_updates_from_commits_of_main_without_any_flag()
    {
        _number = "0.9.0-main.40";
        _feed.Versions = "\"1.0.0\"";

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("2 commits behind main", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Release 1.0.0", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_clone_chosen_once_is_remembered_and_the_next_update_uses_it()
    {
        _feed.Versions = "\"1.0.0\"";

        await RunAsync(true, UpdateSource.Feed, "update", "--check", "--clone", _temp.Combine("clone"));
        var (_, output) = await RunAsync(true, UpdateSource.Feed, "update", "--check");

        Assert.Contains("2 commits behind main", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pool_self_update_of_a_feed_install_looks_for_a_newer_release_not_for_commits()
    {
        _feed.Versions = "\"1.0.0\"";
        await RunAsync(true, UpdateSource.Feed, "pool", "self-update", "--on");

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "pool", "self-update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("Would update 0.9.0 to 1.0.0", output, StringComparison.Ordinal);
        Assert.Empty(_runs); // no git fetch, no gh
        Assert.DoesNotContain(_feed.Urls, r => r.Contains("commits", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pool_self_update_of_a_clone_build_still_reads_origin_main()
    {
        _number = "0.9.0-main.40";
        await RunAsync(true, UpdateSource.Feed, "pool", "self-update", "--on");

        await RunAsync(true, UpdateSource.Feed, "pool", "self-update", "--check");

        Assert.Contains(_runs, r => r is ["git", "fetch", "origin", "main"]);
    }

    // ---------- a workspace database newer than this build ----------

    private int NewerDatabase()
    {
        var workspace = new Workspace(_temp.Combine("ws"));
        var repo = _temp.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        var unknown = Workspace.LatestVersion + 1;
        using var connection = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False");
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = $"INSERT INTO schema_version (version, name, applied_at) VALUES ({unknown}, 'from-a-newer-build', 'x')";
        insert.ExecuteNonQuery();
        return unknown;
    }

    [Theory]
    [InlineData("project", "list")]
    [InlineData("task", "list", "--project", "shop")]
    public async Task Every_command_says_the_tool_is_older_than_the_database_and_exits_with_failure(params string[] args)
    {
        var unknown = NewerDatabase();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, new StringWriter(), error) { DoctorChecksTools = false };

        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal($"This Autopilot (version {AppVersion.Current().Number}) is older than the workspace database (migration {unknown}). Update with: autopilot update{Environment.NewLine}", error.ToString());
    }

    [Fact]
    public async Task Check_and_update_still_run_against_a_database_with_an_unknown_migration()
    {
        NewerDatabase();

        var (checkExit, checkOutput) = await RunAsync(true, "update", "--check");
        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(0, checkExit);
        Assert.Contains("Autopilot 0.9.0 (abc1234)", checkOutput, StringComparison.Ordinal);
        Assert.Contains("2 commits behind main", checkOutput, StringComparison.Ordinal);
        Assert.Equal(0, exit);
        Assert.Contains("pool state cannot be read", output, StringComparison.Ordinal);
        Assert.Contains("is installed", output, StringComparison.Ordinal);
        Assert.Contains(_runs, r => r is ["git", "pull", "--ff-only", "origin", "main"]);
    }

    // ---------- while a pool runs: --wait and --force ----------

    /// <summary>A pool run of project shop with one agent. It ends on its own once the pool is paused (or paused now).</summary>
    private Task StartFakePool(bool recordCommand = true)
    {
        var workspace = new Workspace(_temp.Combine("ws"));
        var repo = _temp.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        var state = new PoolStateStore(workspace, "shop");
        _alive.Add(4321);
        state.Beat(4321, DateTimeOffset.UtcNow);
        state.SetSlot("7", "running", null, DateTimeOffset.UtcNow, PoolStages.Build);
        if (recordCommand)
        {
            PoolRunCommandStore.Save(workspace, "shop", new PoolRunCommand(4321, "autopilot", ["pool", "run", "--project", "shop"], repo));
        }

        return Task.Run(async () =>
        {
            await Autopilot.TestSupport.Wait.UntilAsync(() => state.CurrentPause() is not null, "the update to pause the pool");
            state.ClearSlots();
            state.EndBeat(4321);
            _alive.Remove(4321);
        });
    }

    [Fact]
    public async Task Update_while_a_pool_runs_is_refused_and_names_both_flags()
    {
        _ = StartFakePool();

        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(1, exit);
        Assert.Contains("--wait", output, StringComparison.Ordinal);
        Assert.Contains("--force", output, StringComparison.Ordinal);
        Assert.Empty(_runs);
        Assert.Null(new PoolStateStore(new Workspace(_temp.Combine("ws")), "shop").CurrentPause());
    }

    [Theory]
    [InlineData("--wait")]
    [InlineData("--force")]
    public async Task The_flag_pauses_the_pool_updates_and_starts_the_pool_again(string flag)
    {
        var pool = StartFakePool();

        var (exit, output) = await RunAsync(true, "update", flag);
        await pool;

        Assert.Equal(0, exit);
        Assert.Contains("is installed", output, StringComparison.Ordinal);
        Assert.Contains(_runs, r => r is ["dotnet", "tool", "update", ..]);
        var started = Assert.Single(_launched);
        Assert.Equal(["pool", "run", "--project", "shop"], started.Args);
        Assert.Null(new PoolStateStore(new Workspace(_temp.Combine("ws")), "shop").CurrentPause());
    }

    // ---------- checks before the first pause (issue 935) ----------

    private PoolStateStore ShopState => new(new Workspace(_temp.Combine("ws")), "shop");

    [Theory]
    [InlineData("--wait")]
    [InlineData("--force")]
    public async Task A_clone_with_changed_tracked_files_is_refused_before_any_pool_is_paused_or_stopped(string flag)
    {
        _ = StartFakePool();
        _dirty = " M src/File.cs\n";

        var (exit, output) = await RunAsync(true, "update", flag);

        Assert.Equal(1, exit);
        Assert.Contains("local changes", output, StringComparison.Ordinal);
        Assert.Null(ShopState.CurrentPause());
        Assert.Single(ShopState.Slots(), s => s.State == "running");
        Assert.Empty(_launched);
        Assert.DoesNotContain(_runs, r => r[0] == "dotnet" || r[1] == "pull");
    }

    [Fact]
    public async Task An_untracked_file_the_pull_does_not_touch_does_not_refuse()
    {
        _dirty = "?? notes.md\n";
        _untracked = "notes.md\n";
        _incoming = "docs/new.md\n";
        var pool = StartFakePool();

        var (exit, output) = await RunAsync(true, "update", "--wait");
        await pool;

        Assert.Equal(0, exit);
        Assert.Contains("is installed", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_untracked_file_the_pull_would_overwrite_refuses_before_any_pause()
    {
        _untracked = "notes.md\n";
        _incoming = "notes.md\n";
        _ = StartFakePool();

        var (exit, output) = await RunAsync(true, "update", "--wait");

        Assert.Equal(1, exit);
        Assert.Contains("would overwrite: notes.md", output, StringComparison.Ordinal);
        Assert.Null(ShopState.CurrentPause());
    }

    [Fact]
    public async Task The_source_and_version_are_named_before_the_wait_and_a_remembered_clone_says_why()
    {
        var other = _temp.Combine("other");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        await RunAsync(true, UpdateSource.Feed, "update", "--check", "--clone", other);
        var pool = StartFakePool();

        var (exit, output) = await RunAsync(true, UpdateSource.Feed, "update", "--wait");
        await pool;

        Assert.Equal(0, exit);
        var source = output.IndexOf("Updating from the clone", StringComparison.Ordinal);
        Assert.True(source >= 0);
        Assert.Contains("main at 9f8e7d6", output, StringComparison.Ordinal);
        Assert.Contains("clone chosen in Settings: " + Path.GetFullPath(other), output, StringComparison.Ordinal);
        Assert.True(source < output.IndexOf("Paused the pool", StringComparison.Ordinal));
        Assert.True(output.IndexOf("clone chosen in Settings", StringComparison.Ordinal) < output.IndexOf("Paused the pool", StringComparison.Ordinal));
    }

    [Fact]
    public async Task From_feed_forgets_the_remembered_clone_and_updates_from_nuget()
    {
        _feed.Versions = "\"1.0.0\"";
        await RunAsync(true, UpdateSource.Feed, "update", "--check", "--clone", _temp.Combine("clone"));

        var (exit, output) = await RunAsync(true, "update", "--from-feed");

        Assert.Equal(0, exit);
        Assert.Contains("Updating from NuGet.org", output, StringComparison.Ordinal);
        Assert.Contains("The newest release of Autopilot is installed", output, StringComparison.Ordinal);
        Assert.Equal([["dotnet", "tool", "update", "--global", "Autopilot", "--add-source", "https://api.nuget.org/v3/index.json"]], _runs);
        Assert.Null(new UpdateSettings(new WorkspaceSettings(new Workspace(_temp.Combine("ws")))).Clone);

        var (clash, _) = await RunAsync(true, "update", "--from-feed", "--from-clone");
        Assert.Equal(1, clash);
    }

    [Fact]
    public async Task A_pool_run_that_cannot_be_started_again_gets_its_command_printed()
    {
        var pool = StartFakePool(recordCommand: false);

        var (exit, output) = await RunAsync(true, "update", "--wait");
        await pool;

        Assert.Equal(0, exit);
        Assert.Empty(_launched);
        Assert.Contains("Start it yourself:", output, StringComparison.Ordinal);
        Assert.Contains("autopilot pool run --project shop", output, StringComparison.Ordinal);
    }
}
