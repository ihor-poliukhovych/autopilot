using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.SelfUpdate;
using Autopilot.Core.Tasks;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Updates;

/// <summary>Update while a pool runs, against a fake pool: agents finish tick by tick, a merge takes a while, nothing real is stopped.</summary>
public sealed class PoolUpdateCoordinatorTests : IDisposable
{
    private const string Head = "9f8e7d6c5b4a39281706f5e4d3c2b1a098765432";
    private const int PoolPid = 4321;

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly HashSet<int> _alive = [];
    private readonly List<string> _events = [];
    private readonly List<string[]> _runs = [];
    private readonly List<(string File, string[] Args, string Cwd)> _launched = [];
    private readonly List<int> _killed = [];
    private readonly Workspace.Workspace _workspace;
    private DateTimeOffset _clock = DateTimeOffset.UtcNow;
    private Action _tick = () => { };

    public PoolUpdateCoordinatorTests()
    {
        _workspace = new Workspace.Workspace(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(Path.Combine(_temp, "clone", ".git"));
        new ProjectRegistry(_workspace).Add(new NewProject("shop", repo));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PoolStateStore State => new(_workspace, "shop");

    private sealed class Launcher(PoolUpdateCoordinatorTests owner) : IJobLauncher
    {
        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
        {
            owner._launched.Add((fileName, [.. arguments], workingDirectory));
            owner._events.Add("launch");
            return 99;
        }
    }

    private sealed class Killer(PoolUpdateCoordinatorTests owner) : IProcessKiller
    {
        public void Kill(int pid)
        {
            owner._killed.Add(pid);
            owner._alive.Remove(pid);
            new PoolStateStore(owner._workspace, "shop").EndBeat(pid);
            owner._events.Add("kill");
        }
    }

    private sealed class Runner(PoolUpdateCoordinatorTests owner) : IUpdateRunner
    {
        public Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
        {
            string[] call = [file, .. arguments];
            owner._runs.Add(call);
            if (call is ["dotnet", "tool", "update", ..])
            {
                var paused = owner.State.CurrentPause() is not null;
                owner._events.Add($"update(paused={paused},slots={owner.State.Slots().Count(s => s.State == "running")})");
            }

            return Task.FromResult(call switch
            {
                ["git", "status", ..] => new RunOutcome(0, string.Empty),
                ["git", "rev-parse", ..] => new RunOutcome(0, "main\n"),
                ["git", "rev-list", ..] => new RunOutcome(0, "55\n"),
                ["git", "ls-files", ..] => new RunOutcome(0, string.Empty),
                _ => new RunOutcome(0, "ok"),
            });
        }
    }

    private PoolUpdateOptions Options(TimeSpan? stopTimeout = null) => new()
    {
        IsProcessAlive = _alive.Contains,
        Now = () => _clock,
        Launcher = new Launcher(this),
        Killer = new Killer(this),
        Poll = TimeSpan.FromSeconds(1),
        StopTimeout = stopTimeout ?? TimeSpan.FromSeconds(30),
        Delay = (span, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            _clock += span;
            _tick();
            return Task.CompletedTask;
        },
    };

    private sealed class Versions(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"versions\":[" + json + "]}") });
    }

    private UpdateService Service(string versions = "\"1.0.0\"") => new(_workspace, new UpdateOptions
    {
        Http = new HttpClient(new Versions(versions)),
        Packages = new PackageFeedOptions { VersionsUrl = "https://feed.test/index.json" },
        Current = new AppVersion("0.9.0", "abc1234"),
        Runner = new Runner(this),
        Launcher = new Launcher(this),
        IsProcessAlive = _alive.Contains,
        Now = () => _clock,
        ToolsFolder = Path.Combine(_temp, "tools"),
        ProcessPath = Path.Combine(_temp, "tools", "autopilot.exe"),
        RunsInPlace = true,
        BuiltFrom = Path.Combine(_temp, "clone"),
    });

    private static UpdateInfo Info() => new(Head, 2, [new CommitLine("9f8e7d6", "fix: third")], "https://feed.test/web/abc1234...9f8e7d6");

    /// <summary>A pool run of project shop with its agents. It ends by itself once it is paused and no agent is left; "pause now" ends it at once.</summary>
    private void StartPool(int agents, int mergeTicks = 0, bool recordCommand = true, bool neverEnds = false)
    {
        _alive.Add(PoolPid);
        State.Beat(PoolPid, _clock);
        new ProjectRunLock(_workspace, _alive.Contains, () => PoolPid).Acquire("shop", PoolUpdateCoordinator.PoolRunOwner);
        for (var i = 1; i <= agents; i++)
        {
            State.SetSlot(i.ToString(), "running", null, _clock, i == 1 && mergeTicks > 0 ? PoolStages.Merging : PoolStages.Build);
        }

        if (recordCommand)
        {
            PoolRunCommandStore.Save(_workspace, "shop", new PoolRunCommand(PoolPid, "autopilot", ["pool", "run", "--project", "shop", "--unattended"], Path.Combine(_temp, "repo")));
        }

        var merge = mergeTicks;
        _tick = () =>
        {
            if (!_alive.Contains(PoolPid))
            {
                return;
            }

            State.Beat(PoolPid, _clock);
            var pause = State.CurrentPause();
            if (pause is { } p && PoolStateStore.StopsRunningTasks(p) && merge <= 0)
            {
                State.ClearSlots();
            }

            // One agent ends per tick; the merge slot is the first one and ends when its ticks are used.
            var running = State.Slots().Where(s => s.State == "running").ToList();
            if (running.Count > 0)
            {
                var next = running.FirstOrDefault(s => s.Stage != PoolStages.Merging) ?? running[0];
                if (next.Stage == PoolStages.Merging)
                {
                    if (--merge <= 0)
                    {
                        State.ClearSlot(next.WorkItemId);
                    }
                }
                else
                {
                    State.ClearSlot(next.WorkItemId);
                }
            }

            if (!neverEnds && pause is not null && !State.Slots().Any(s => s.State == "running"))
            {
                _alive.Remove(PoolPid);
                State.EndBeat(PoolPid);
                new ProjectRunLock(_workspace, _alive.Contains).ReleaseIfHeldBy("shop", PoolPid);
                _events.Add("pool-ended");
            }
        };
    }

    // ---------- refusal ----------

    [Fact]
    public async Task Without_a_choice_the_update_is_refused_and_the_text_offers_both_ways()
    {
        StartPool(2);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Refuse, null, null, default);

        Assert.Equal(UpdateState.Refused, outcome.Result.State);
        Assert.Contains("a run is active (pool run)", outcome.Result.Message, StringComparison.Ordinal);
        Assert.Contains("--wait", outcome.Result.Message, StringComparison.Ordinal);
        Assert.Contains("--force", outcome.Result.Message, StringComparison.Ordinal);
        Assert.Empty(_runs);
        Assert.Null(State.CurrentPause());
    }

    [Fact]
    public void Running_names_the_agents_the_tasks_and_whether_the_pool_can_start_again()
    {
        StartPool(3, mergeTicks: 2);

        var running = Assert.Single(new PoolUpdateCoordinator(_workspace, Options()).Running());

        Assert.Equal(("shop", true, 3, 3, true, true), (running.Key, running.IsPool, running.Agents, running.Tasks, running.Merging, running.Restartable));
        Assert.Contains("pool run --project shop", running.Command, StringComparison.Ordinal);
    }

    // ---------- option 1: pause, wait ----------

    [Fact]
    public async Task Pause_and_wait_pauses_waits_for_the_agents_updates_then_starts_the_pool_again()
    {
        StartPool(3);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());
        var counts = new List<int>();

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, running => counts.Add(running.Sum(p => p.Agents)), default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        // The pool is paused first, the agents end one by one, the update runs when none is left, and only then the pool starts again.
        Assert.Equal(["pool-ended", "update(paused=True,slots=0)", "launch"], _events);
        Assert.Equal([3, 2, 1, 0], counts.Distinct());
        Assert.Null(State.CurrentPause());
        var started = Assert.Single(_launched);
        Assert.Equal(["pool", "run", "--project", "shop", "--unattended"], started.Args);
        Assert.Equal(_workspace.Root, started.Cwd);   // the run was recorded with the repository, as earlier versions did
        var pool = Assert.Single(outcome.Pools);
        Assert.True(pool.Restarted);
        var log = PoolUpdateCoordinator.ReadLog(Service());
        Assert.Contains(log, l => l.StartsWith("Paused the pool of project shop", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("Waiting for 3 running agents", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("Started the pool run of project shop again", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(PoolUpdateMode.Wait)]
    [InlineData(PoolUpdateMode.Stop)]
    public async Task With_nothing_newer_to_install_no_pool_is_paused_and_no_agent_is_stopped(PoolUpdateMode mode)
    {
        StartPool(2);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service("\"0.9.0\""), Info(), null, mode, null, null, default);

        Assert.Equal(UpdateState.Refused, outcome.Result.State);
        Assert.Contains("nothing newer", outcome.Result.Message, StringComparison.Ordinal);
        Assert.Null(State.CurrentPause());
        Assert.Equal(2, State.Slots().Count(s => s.State == "running"));
        Assert.Empty(_killed);
        Assert.Empty(_runs);
        Assert.Contains("Updating from NuGet.org", PoolUpdateCoordinator.ReadLog(Service()).First(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_update_writes_no_pause_note_and_leaves_another_updates_pause_as_it_was()
    {
        StartPool(2);
        await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service("\"0.9.0\""), Info(), null, PoolUpdateMode.Wait, null, null, default);
        Assert.False(State.IsUpdatePause);

        var other = new PoolUpdateCoordinator(_workspace, Options());
        var held = other.Pause(other.Running(), _ => { });
        var holders = State.UpdatePauseHolders;

        await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service("\"0.9.0\""), Info(), null, PoolUpdateMode.Stop, null, null, default);

        Assert.Equal(holders, State.UpdatePauseHolders);
        Assert.NotNull(State.CurrentPause());
    }

    private sealed class Head7 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"abc1234def5678\",\"commit\":{\"message\":\"fix: x\"}}") });
    }

    [Theory]
    [InlineData(PoolUpdateMode.Wait)]
    [InlineData(PoolUpdateMode.Stop)]
    public async Task With_a_clone_already_at_the_head_of_main_no_pool_is_paused_and_no_agent_is_stopped(PoolUpdateMode mode)
    {
        StartPool(2);
        var clone = new UpdateService(_workspace, new UpdateOptions
        {
            Http = new HttpClient(new Head7()),
            Current = new AppVersion("0.9.0", "abc1234"),
            Runner = new Runner(this),
            Launcher = new Launcher(this),
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            ToolsFolder = Path.Combine(_temp, "tools"),
            ProcessPath = Path.Combine(_temp, "tools", "autopilot.exe"),
            RunsInPlace = true,
            BuiltFrom = Path.Combine(_temp, "clone"),
        }, UpdateSource.Clone);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(clone, Info(), null, mode, null, null, default);

        Assert.Equal(UpdateState.Refused, outcome.Result.State);
        Assert.Contains("nothing newer", outcome.Result.Message, StringComparison.Ordinal);
        Assert.Null(State.CurrentPause());
        Assert.Equal(2, State.Slots().Count(s => s.State == "running"));
        Assert.Empty(_killed);
        Assert.Empty(_launched);
        Assert.DoesNotContain(_runs, r => r is ["git", "pull", ..] or ["dotnet", ..]);
    }

    [Fact]
    public async Task A_merge_in_progress_is_waited_for()
    {
        StartPool(2, mergeTicks: 4);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        Assert.Contains("update(paused=True,slots=0)", _events);
        Assert.DoesNotContain(_events, e => e == "kill");
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("a merge in progress", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_resumes_the_pool_and_updates_nothing()
    {
        StartPool(3);
        using var cancel = new CancellationTokenSource();
        var inner = _tick;
        var ticks = 0;
        _tick = () => { inner(); if (++ticks == 1) { cancel.Cancel(); } };
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, cancel.Token);

        Assert.True(outcome.Cancelled);
        Assert.Equal(UpdateState.Refused, outcome.Result.State);
        Assert.Null(State.CurrentPause());
        Assert.Empty(_runs);
        // The pool process is still going (agents were still running), so it is not started a second time.
        Assert.Empty(_launched);
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("is running again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pause_a_person_made_before_stays_after_the_update()
    {
        StartPool(1);
        State.PauseByPerson(_clock);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        Assert.NotNull(State.CurrentPause());
        Assert.Empty(_launched);
    }

    // ---------- option 2: stop and restart ----------

    [Fact]
    public async Task Update_now_stops_the_agents_updates_and_starts_the_pool_again_the_same_way()
    {
        StartPool(4);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());
        var pauseSeen = new List<string>();
        var inner = _tick;
        _tick = () => { pauseSeen.Add(State.CurrentPause()?.Reason ?? "none"); inner(); };

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Stop, null, null, default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        Assert.Contains(PoolStateStore.PersonPauseNowReason, pauseSeen);
        Assert.Equal(["pool-ended", "update(paused=True,slots=0)", "launch"], _events);
        Assert.Empty(_killed);
        Assert.Equal(["pool", "run", "--project", "shop", "--unattended"], Assert.Single(_launched).Args);
        Assert.Null(State.CurrentPause());
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.StartsWith("Stopped the agents of project shop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_now_waits_for_a_merge_before_it_stops_the_agents()
    {
        StartPool(3, mergeTicks: 3);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());
        var pauseWhileMerging = new List<string>();
        var inner = _tick;
        _tick = () =>
        {
            if (State.Slots().Any(s => s.Stage == PoolStages.Merging))
            {
                pauseWhileMerging.Add(State.CurrentPause()?.Reason ?? "none");
            }

            inner();
        };

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Stop, null, null, default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        Assert.NotEmpty(pauseWhileMerging);
        Assert.DoesNotContain(PoolStateStore.PersonPauseNowReason, pauseWhileMerging);
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("merge into the integration branch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_that_does_not_end_is_stopped_by_its_recorded_process_only()
    {
        StartPool(1, neverEnds: true);
        // A second, unrelated process of another project must not be touched.
        _alive.Add(5555);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options(TimeSpan.FromSeconds(5)));

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Stop, null, null, default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        Assert.Equal([PoolPid], _killed);
        Assert.Contains(5555, _alive);
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains($"recorded process {PoolPid}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_that_cannot_be_started_again_says_so_and_shows_the_command()
    {
        StartPool(2, recordCommand: false);
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Stop, null, null, default);

        Assert.Equal(UpdateState.Updated, outcome.Result.State);
        Assert.Empty(_launched);
        var pool = Assert.Single(outcome.Pools);
        Assert.False(pool.Restarted);
        Assert.Equal("autopilot pool run --project shop", pool.Command);
        // The pause is lifted, so the command a person runs does not stop at once.
        Assert.Null(State.CurrentPause());
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("Start it yourself", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_command_recorded_by_an_older_run_is_not_used()
    {
        StartPool(1, recordCommand: false);
        PoolRunCommandStore.Save(_workspace, "shop", new PoolRunCommand(111, "autopilot", ["pool", "run", "--project", "shop", "--limit", "9"], _temp));
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.Empty(_launched);
        Assert.False(Assert.Single(outcome.Pools).Restarted);
    }

    // ---------- pool.startCommand: a start script in the workspace (ADR 0293) ----------

    private string StartScriptsFolder => _workspace.ProjectFolder("shop");

    // Windows starts only a .cmd, .bat or .exe file.
    private static readonly string StartScriptName = OperatingSystem.IsWindows() ? "start-pool.cmd" : "start-pool.sh";

    private string WriteStartScript(string? setting = null)
    {
        setting ??= StartScriptName;
        Directory.CreateDirectory(StartScriptsFolder);
        File.WriteAllText(Path.Combine(StartScriptsFolder, "autopilot.json"), System.Text.Json.JsonSerializer.Serialize(new { pool = new { startCommand = setting } }));
        var path = Path.Combine(StartScriptsFolder, setting.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        MakeExecutable(path);
        return path;
    }

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static bool TryLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    [Fact]
    public async Task With_a_start_script_the_restart_runs_it_in_the_repository_not_the_plain_pool_run()
    {
        StartPool(2);
        var script = WriteStartScript();
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        var started = Assert.Single(_launched);
        Assert.Equal(Path.GetFullPath(script), started.File);
        Assert.Empty(started.Args);
        Assert.Equal(Path.Combine(_temp, "repo"), started.Cwd);
        Assert.True(Assert.Single(outcome.Pools).Restarted);
        Assert.DoesNotContain(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("without the environment", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("absolute")]
    [InlineData("dotdot")]
    [InlineData("dotdot-inside")]
    [InlineData("link-file")]
    [InlineData("link-folder")]
    [InlineData("missing")]
    public async Task A_refused_or_missing_start_script_leaves_the_pool_stopped_and_says_why(string kind)
    {
        StartPool(1);
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "evil.sh"), "x");
        var setting = kind switch
        {
            "absolute" => Path.Combine(outside, "evil.sh"),
            "dotdot" => "../../../outside/evil.sh",
            "dotdot-inside" => "sub/../start.sh",
            "link-file" => "link.sh",
            "link-folder" => "linked/evil.sh",
            _ => "gone.sh",
        };
        WriteStartScript(kind == "absolute" ? "ok.sh" : "start-pool.sh");
        File.WriteAllText(Path.Combine(StartScriptsFolder, "autopilot.json"), System.Text.Json.JsonSerializer.Serialize(new { pool = new { startCommand = setting } }));
        if (kind == "link-file" && !TryLink(Path.Combine(StartScriptsFolder, "link.sh"), Path.Combine(outside, "evil.sh")))
        {
            return;
        }

        if (kind == "link-folder")
        {
            try { Directory.CreateSymbolicLink(Path.Combine(StartScriptsFolder, "linked"), outside); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        }

        var outcome = await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.Empty(_launched);
        var pool = Assert.Single(outcome.Pools);
        Assert.False(pool.Restarted);
        Assert.Equal("autopilot pool run --project shop", pool.Command);
        var line = Assert.Single(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("was not started", StringComparison.Ordinal));
        Assert.Contains("project shop", line, StringComparison.Ordinal);
        Assert.Contains("stays stopped", line, StringComparison.Ordinal);
        Assert.Contains("start it by hand", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("replaced-by-link")]
    public async Task The_start_script_is_checked_again_right_before_the_start(string change)
    {
        StartPool(2);
        var script = WriteStartScript();
        var outside = Path.Combine(_temp, "outside.sh");
        File.WriteAllText(outside, "x");
        var inner = _tick;
        _tick = () =>
        {
            inner();
            // The script is valid at the pause and while the agents end; it changes once the pool has ended.
            if (!_alive.Contains(PoolPid) && File.Exists(script) && new FileInfo(script).LinkTarget is null)
            {
                File.Delete(script);
                if (change == "replaced-by-link" && !TryLink(script, outside))
                {
                    File.WriteAllText(script, "same");
                }
            }
        };

        var outcome = await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        if (change == "replaced-by-link" && new FileInfo(script).LinkTarget is null)
        {
            return; // links cannot be made here
        }

        Assert.Empty(_launched);
        Assert.False(Assert.Single(outcome.Pools).Restarted);
        Assert.Contains(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("project shop", StringComparison.Ordinal) && l.Contains("was not started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_the_setting_the_output_names_the_project_and_says_the_environment_was_not_kept_and_no_value_is_written()
    {
        StartPool(1);
        // The environment of the earlier run only ever lives in this dictionary: nothing in the product reads or stores it.
        var earlierEnvironment = new Dictionary<string, string> { ["TEST_DB"] = "Server=db;Password=s3cr3t-value-7731" };
        var lines = new List<string>();

        var outcome = await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, lines.Add, null, default);

        Assert.Equal(["pool", "run", "--project", "shop", "--unattended"], Assert.Single(_launched).Args);
        var warning = Assert.Single(lines, l => l.Contains("without the environment of the earlier run", StringComparison.Ordinal));
        Assert.Contains("project shop", warning, StringComparison.Ordinal);
        Assert.Contains("pool run --project shop", warning, StringComparison.Ordinal);
        var everything = string.Join('\n', lines.Concat(PoolUpdateCoordinator.ReadLog(Service())))
            + new WorkspaceSettings(_workspace).Get("pool.runCommand.shop")
            + File.ReadAllText(PoolUpdateCoordinator.LogPath(Service()))
            + UpdateService.Script("1.0.0", @"D:\u\1.0.0", null, new UpdateRestart(string.Empty, [], null, [PoolRunCommandStore.Load(_workspace, "shop")!]), 7, @"D:\u\update.log");
        Assert.DoesNotContain(earlierEnvironment["TEST_DB"], everything, StringComparison.Ordinal);
        Assert.Single(outcome.Pools);
    }

    // ---------- Windows: the helper script starts the pool ----------

    [Fact]
    public void The_helper_script_starts_a_start_script_by_its_quoted_path()
    {
        var run = new PoolRunCommand(0, @"D:\ws\projects\shop\start pool.cmd", [], @"D:\repo", IsStartScript: true);
        var script = UpdateService.Script("1.0.0", @"D:\u\1.0.0", null, new UpdateRestart(string.Empty, [], null, [run]), 7, @"D:\u\update.log");

        Assert.Contains("pushd \"D:\\repo\"", script, StringComparison.Ordinal);
        Assert.Contains("start \"\" \"D:\\ws\\projects\\shop\\start pool.cmd\"\r\n", script, StringComparison.Ordinal);
        Assert.DoesNotContain("pool run --project", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_helper_script_starts_the_stopped_pool_runs_after_the_install()
    {
        var run = new PoolRunCommand(1, @"C:\tools\autopilot.exe", ["pool", "run", "--project", "shop"], @"D:\repo");
        var script = UpdateService.Script("1.0.0", @"D:\u\1.0.0", null, new UpdateRestart(string.Empty, [], null, [run]), 7, @"D:\u\update.log");

        Assert.Contains("pushd \"D:\\repo\"", script, StringComparison.Ordinal);
        Assert.Contains("start \"\" C:\\tools\\autopilot.exe pool run --project shop", script, StringComparison.Ordinal);
        Assert.DoesNotContain("start \"\" \"\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scheduled_update_lifts_the_pause_and_leaves_the_start_to_the_helper()
    {
        StartPool(1);
        var service = new UpdateService(_workspace, new UpdateOptions
        {
            Current = new AppVersion("0.9.0", "abc1234"),
            Runner = new Runner(this),
            Launcher = new Launcher(this),
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            ToolsFolder = Path.Combine(_temp, "tools"),
            ProcessPath = Path.Combine(_temp, "tools", "autopilot.exe"),
            RunsInPlace = false,
            OwnPid = 777,
            BuiltFrom = Path.Combine(_temp, "clone"),
        });
        var coordinator = new PoolUpdateCoordinator(_workspace, Options());

        var outcome = await coordinator.ApplyAsync(service, Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.Equal(UpdateState.Scheduled, outcome.Result.State);
        Assert.Null(State.CurrentPause());
        // The only launch is the helper script, which starts the pool run itself.
        Assert.Equal("cmd.exe", Assert.Single(_launched).File);
        Assert.Contains("pool run --project shop --unattended", File.ReadAllText(Path.Combine(service.UpdatesFolder, "update.cmd")), StringComparison.Ordinal);
        Assert.True(Assert.Single(outcome.Pools).Restarted);
    }

    // ---------- the stricter rule: one plain file name, a regular file, directly in the project's folder ----------

    private string Outside()
    {
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "evil.sh"), "#!/bin/sh\nexit 0\n");
        MakeExecutable(Path.Combine(outside, "evil.sh"));
        return outside;
    }

    [Theory]
    [InlineData("out")]
    [InlineData("tasks")]
    [InlineData("related")]
    [InlineData("research")]
    public void A_script_in_a_subfolder_is_refused(string folder)
    {
        var script = WriteStartScript(folder + "/start.sh");

        var result = PoolStartScript.Check(StartScriptsFolder, folder + "/start.sh");

        Assert.True(File.Exists(script));
        Assert.Null(result.Path);
    }

    [Fact]
    public void A_link_chain_through_a_linked_subfolder_is_refused()
    {
        var outside = Outside();
        Directory.CreateDirectory(Path.Combine(StartScriptsFolder, "inner"));
        try { Directory.CreateSymbolicLink(Path.Combine(StartScriptsFolder, "inner", "sub"), outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        if (!TryLink(Path.Combine(StartScriptsFolder, "f.sh"), Path.Combine("inner", "sub", "evil.sh")))
        {
            return;
        }

        Assert.Null(PoolStartScript.Check(StartScriptsFolder, "f.sh").Path);
    }

    [Theory]
    [InlineData("to-a-file-inside")]
    [InlineData("to-itself")]
    public void A_link_is_refused_wherever_it_leads(string kind)
    {
        WriteStartScript();
        var link = Path.Combine(StartScriptsFolder, "link.sh");
        if (!TryLink(link, kind == "to-itself" ? link : Path.Combine(StartScriptsFolder, StartScriptName)))
        {
            return;
        }

        var result = PoolStartScript.Check(StartScriptsFolder, "link.sh");

        Assert.Null(result.Path);
        Assert.Contains("link", result.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void The_name_of_the_file_autopilot_writes_on_windows_is_refused()
    {
        WriteStartScript(".pool-start.cmd");

        Assert.Null(PoolStartScript.Check(StartScriptsFolder, ".pool-start.cmd").Path);
    }

    [Fact]
    public void A_project_folder_that_is_a_link_is_accepted()
    {
        WriteStartScript();
        var linked = Path.Combine(_temp, "linked-project");
        try { Directory.CreateSymbolicLink(linked, StartScriptsFolder); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }

        Assert.NotNull(PoolStartScript.Check(linked, StartScriptName).Path);
    }

    [Theory]
    [InlineData("PASSWORD=s3cr3t-7731 ./start.sh")]
    [InlineData("PASSWORD=s3cr3t-7731")]
    [InlineData("start.sh --token s3cr3t-7731")]
    public async Task A_pasted_command_line_is_refused_and_its_value_is_written_nowhere(string setting)
    {
        StartPool(1);
        WriteSettings(new { pool = new { startCommand = setting } });
        var lines = new List<string>();

        await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, lines.Add, null, default);

        Assert.Empty(_launched);
        var everything = string.Join('\n', lines.Concat(PoolUpdateCoordinator.ReadLog(Service()))) + State.CurrentPause()?.Reason;
        Assert.DoesNotContain("s3cr3t-7731", everything, StringComparison.Ordinal);
    }

    // ---------- a refused script keeps the pool paused ----------

    private void WriteSettings(object settings)
    {
        Directory.CreateDirectory(StartScriptsFolder);
        File.WriteAllText(Path.Combine(StartScriptsFolder, "autopilot.json"), System.Text.Json.JsonSerializer.Serialize(settings));
    }

    private Task<PoolUpdateOutcome> Update() =>
        new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

    private PoolAutoStartResult AutoStart()
    {
        new WorkspaceSettings(_workspace).SetAutopilotMode(true);
        var pool = new PoolService(_workspace, "shop");
        if (pool.List().Count == 0)
        {
            var task = new LocalTaskService(_workspace, "shop").Add("Queued", "Do it.");
            pool.Add(task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return PoolAutoStart.TryStart(State, pool, new PoolConfig(), new ScheduleService(_workspace, "shop", new NoScheduler(), null, _temp), new Launcher(this),
            "autopilot", [], "shop", _workspace.Root, Path.Combine(_temp, "repo"), "1", _alive.Contains, _clock);
    }

    [Fact]
    public async Task After_a_refused_script_the_pool_stays_paused_with_a_reason_and_auto_start_starts_nothing()
    {
        StartPool(1);
        WriteSettings(new { pool = new { startCommand = "gone.sh" } });

        await Update();

        var pause = State.CurrentPause();
        Assert.NotNull(pause);
        Assert.Contains("gone.sh", pause.Reason, StringComparison.Ordinal);
        Assert.False(AutoStart().Started);
        Assert.Empty(_launched);
    }

    [Fact]
    public async Task A_script_that_is_not_executable_is_named_and_the_plain_pool_run_is_not_advised()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        StartPool(1);
        var script = WriteStartScript();
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var outcome = await Update();

        Assert.Empty(_launched);
        Assert.NotNull(State.CurrentPause());
        Assert.Equal("\"" + script + "\"", Assert.Single(outcome.Pools).Command);
        var line = Assert.Single(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("was not started", StringComparison.Ordinal));
        Assert.Contains("start-pool.sh is not executable", line, StringComparison.Ordinal);
        Assert.DoesNotContain("pool run", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pause_a_person_sets_while_the_update_waits_is_kept()
    {
        StartPool(2);
        var inner = _tick;
        _tick = () =>
        {
            State.PauseByPerson(_clock, now: true);
            inner();
        };

        await Update();

        Assert.Empty(_launched);
        Assert.Equal(PoolStateStore.PersonPauseNowReason, State.CurrentPause()?.Reason);
    }

    [Fact]
    public async Task A_null_pool_section_restarts_the_pool_as_without_the_setting()
    {
        StartPool(1);
        WriteSettings(new { pool = (object?)null });

        await Update();

        Assert.Equal("autopilot", Assert.Single(_launched).File);
    }

    [Theory]
    [InlineData("invalid-json")]
    [InlineData("no-permission")]
    public async Task Settings_that_cannot_be_read_do_not_throw_and_claim_no_start_script(string kind)
    {
        StartPool(1);
        WriteSettings(new { });
        var file = Path.Combine(StartScriptsFolder, "autopilot.json");
        if (kind == "invalid-json")
        {
            File.WriteAllText(file, "{ nonsense");
        }
        else if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }
        else
        {
            File.SetUnixFileMode(file, UnixFileMode.None);
        }

        await Update();

        Assert.Empty(_launched);
        var line = Assert.Single(PoolUpdateCoordinator.ReadLog(Service()), l => l.Contains("was not started", StringComparison.Ordinal));
        Assert.Contains("settings of project shop cannot be read", line, StringComparison.Ordinal);
        Assert.DoesNotContain("start script", line, StringComparison.Ordinal);
    }

    // ---------- every automatic start ----------

    [Fact]
    public void Auto_start_starts_the_checked_script_and_no_second_starter_launches_it_again()
    {
        var script = WriteStartScript();

        var first = AutoStartWithScript();
        _alive.Add(99); // the fake launcher's process is alive and has not registered a pool run yet
        var second = AutoStartWithScript();

        Assert.True(first.Started);
        Assert.False(second.Started);
        Assert.Equal(script, Assert.Single(_launched).File);
    }

    [Fact]
    public void Auto_start_with_a_refused_script_starts_nothing_and_holds_the_pool()
    {
        WriteSettings(new { pool = new { startCommand = "gone.sh" } });

        var result = AutoStartWithScript();

        Assert.False(result.Started);
        Assert.Contains("gone.sh", result.Message, StringComparison.Ordinal);
        Assert.Empty(_launched);
        Assert.True(PoolStateStore.IsHeldStart(State.CurrentPause()));
    }

    [Fact]
    public void A_person_can_pause_a_held_pool()
    {
        State.HoldStart("gone", _clock);

        Assert.True(State.PauseByPerson(_clock));
        Assert.Equal(PoolStateStore.PersonPauseReason, State.CurrentPause()?.Reason);
    }

    private sealed class FailingLauncher : IJobLauncher
    {
        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory) => throw new InvalidOperationException("no such program");
    }

    [Fact]
    public async Task A_script_that_cannot_be_launched_keeps_the_pool_paused()
    {
        StartPool(1);
        var script = WriteStartScript();
        var options = new PoolUpdateOptions
        {
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            Launcher = new FailingLauncher(),
            Killer = new Killer(this),
            Delay = (span, _) => { _clock += span; _tick(); return Task.CompletedTask; },
        };

        var outcome = await new PoolUpdateCoordinator(_workspace, options).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.Equal("\"" + script + "\"", Assert.Single(outcome.Pools).Command);
        Assert.Contains("could not be launched", State.CurrentPause()!.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_self_update_does_not_restart_a_pool_that_has_a_start_script_with_the_plain_command(bool withScript)
    {
        StartPool(1);
        if (withScript)
        {
            WriteStartScript();
        }

        var host = new SelfUpdateHost(_workspace, new SelfUpdateHostOptions
        {
            Repository = Path.Combine(_temp, "repo"),
            Runner = new Runner(this),
            Launcher = new Launcher(this),
            Killer = new Killer(this),
            // Once the self-update has paused the pool, its run ends by itself before anyone looks again.
            IsProcessAlive = pid =>
            {
                for (var turns = 0; turns < 100 && State.CurrentPause() is not null && _alive.Contains(PoolPid); turns++)
                {
                    _tick();
                }

                return _alive.Contains(pid);
            },
            Now = () => _clock,
            UiPort = 1,
            Scheduler = new NoScheduler(),
            StopUi = () => false,
            TaskWait = TimeSpan.FromSeconds(60),
        });
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var stop = await host.StopPoolsAsync(_ => { }, safety.Token);

        Assert.NotNull(stop);
        Assert.Equal(withScript ? 0 : 1, stop.Commands.Count);
        Assert.Equal(withScript ? 0 : 1, stop.PausedByUpdate.Count);
        Assert.Equal(withScript, PoolStateStore.IsHeldStart(State.CurrentPause()));
    }

    [Fact]
    public void The_self_update_keeps_a_pause_a_person_set_while_it_ran()
    {
        var host = new SelfUpdateHost(_workspace, new SelfUpdateHostOptions
        {
            Repository = Path.Combine(_temp, "repo"),
            Runner = new Runner(this),
            Launcher = new Launcher(this),
            Killer = new Killer(this),
            UiPort = 1,
            Scheduler = new NoScheduler(),
            StopUi = () => false,
        });
        State.PauseByPerson(_clock);
        State.MarkUpdatePause();
        State.PauseByPerson(_clock);

        host.ResumePools(new PoolStop([], ["shop"]), _ => { });

        Assert.NotNull(State.CurrentPause());
        State.Resume();
        State.PauseByPerson(_clock);
        State.MarkUpdatePause();
        host.ResumePools(new PoolStop([], ["shop"]), _ => { });
        Assert.Null(State.CurrentPause());
    }

    private PoolAutoStartResult AutoStartWithScript()
    {
        new WorkspaceSettings(_workspace).SetAutopilotMode(true);
        var pool = new PoolService(_workspace, "shop");
        if (pool.List().Count == 0)
        {
            var task = new LocalTaskService(_workspace, "shop").Add("Queued", "Do it.");
            pool.Add(task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return PoolAutoStart.TryStart(State, pool, new PoolConfig(), new ScheduleService(_workspace, "shop", new NoScheduler(), null, _temp), new Launcher(this),
            "autopilot", [], "shop", _workspace.Root, Path.Combine(_temp, "repo"), "1", _alive.Contains, _clock, _workspace);
    }

    [Fact]
    public void The_windows_batch_file_of_a_start_script_stops_bare_names_and_escapes_percent()
    {
        var batch = DetachedProcessLauncher.WindowsStartScript(@"D:\a & b%y%\start.cmd");

        Assert.Contains("set \"NoDefaultCurrentDirectoryInExePath=1\"\r\n", batch, StringComparison.Ordinal);
        Assert.EndsWith("\r\n\"D:\\a & b%%y%%\\start.cmd\"\r\n", batch, StringComparison.Ordinal);
    }

    // ---------- settings that cannot be read for a moment ----------

    private string SettingsFile => Path.Combine(StartScriptsFolder, "autopilot.json");

    [Fact]
    public async Task Settings_unreadable_during_an_update_store_no_pause_and_the_next_automatic_start_works()
    {
        StartPool(1);
        WriteSettings(new { });
        File.WriteAllText(SettingsFile, "{ half");

        await Update();

        Assert.Null(State.CurrentPause());
        File.WriteAllText(SettingsFile, "{ }");
        Assert.True(AutoStartWithScript().Started);
    }

    [Fact]
    public void An_auto_start_with_unreadable_settings_starts_nothing_and_stores_no_pause()
    {
        WriteSettings(new { });
        File.WriteAllText(SettingsFile, "{ half");

        var result = AutoStartWithScript();

        Assert.False(result.Started);
        Assert.Contains("cannot be read", result.Message, StringComparison.Ordinal);
        Assert.Null(State.CurrentPause());
        Assert.Empty(_launched);
    }

    // ---------- a person's plain Pause during an update ----------

    [Fact]
    public async Task A_plain_pause_a_person_sets_while_the_update_waits_is_kept()
    {
        StartPool(2);
        var inner = _tick;
        _tick = () =>
        {
            new PoolStateStore(_workspace, "shop").PauseByPerson(_clock, now: false);
            inner();
        };

        await Update();

        Assert.Empty(_launched);
        Assert.Equal(PoolStateStore.PersonPauseReason, State.CurrentPause()?.Reason);
    }

    [Fact]
    public async Task A_plain_pause_a_person_sets_is_kept_when_the_update_stops_the_agents()
    {
        StartPool(2, mergeTicks: 2);
        var inner = _tick;
        var paused = false;
        _tick = () =>
        {
            if (!paused)
            {
                paused = true;
                State.PauseByPerson(_clock);
            }

            inner();
        };

        await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Stop, null, null, default);

        Assert.Empty(_launched);
        Assert.NotNull(State.CurrentPause());
    }

    // ---------- two updates that overlap ----------

    private async Task<(PoolUpdateCoordinator First, IReadOnlyList<PausedPool> FirstPaused, PoolUpdateCoordinator Second, IReadOnlyList<PausedPool> SecondPaused)> Overlap(Action? between = null)
    {
        StartPool(1);
        var first = new PoolUpdateCoordinator(_workspace, Options());
        var second = new PoolUpdateCoordinator(_workspace, Options());
        var running = first.Running();
        var firstPaused = first.Pause(running, _ => { });
        between?.Invoke();
        var secondPaused = second.Pause(running, _ => { });
        await first.WaitAsync(_ => { }, null, default);
        return (first, firstPaused, second, secondPaused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_updates_that_overlap_end_with_the_pool_running_and_only_the_last_one_starts_it(bool firstEndsFirst)
    {
        var (first, firstPaused, second, secondPaused) = await Overlap();

        (firstEndsFirst ? first : second).Restore(firstEndsFirst ? firstPaused : secondPaused, _ => { });

        Assert.Empty(_launched);
        Assert.NotNull(State.CurrentPause());

        (firstEndsFirst ? second : first).Restore(firstEndsFirst ? secondPaused : firstPaused, _ => { });

        Assert.Single(_launched);
        Assert.Null(State.CurrentPause());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_persons_pause_made_while_two_updates_overlap_is_kept(bool beforeTheSecond, bool firstEndsFirst)
    {
        var (first, firstPaused, second, secondPaused) = await Overlap(beforeTheSecond ? () => State.PauseByPerson(_clock) : null);
        if (!beforeTheSecond)
        {
            State.PauseByPerson(_clock);
        }

        (firstEndsFirst ? first : second).Restore(firstEndsFirst ? firstPaused : secondPaused, _ => { });
        (firstEndsFirst ? second : first).Restore(firstEndsFirst ? secondPaused : firstPaused, _ => { });

        Assert.Empty(_launched);
        Assert.NotNull(State.CurrentPause());
    }

    [Fact]
    public async Task A_persons_pause_from_before_two_updates_is_kept()
    {
        State.PauseByPerson(_clock);
        var (first, firstPaused, second, secondPaused) = await Overlap();

        first.Restore(firstPaused, _ => { });
        second.Restore(secondPaused, _ => { });

        Assert.Empty(_launched);
        Assert.NotNull(State.CurrentPause());
    }

    [Fact]
    public async Task The_end_of_one_update_does_not_start_a_pool_that_another_one_stopped()
    {
        var (first, firstPaused, second, secondPaused) = await Overlap();
        await second.StopAsync(secondPaused, _ => { }, null, default);

        first.Restore(firstPaused, _ => { });

        Assert.Empty(_launched);
        second.Restore(secondPaused, _ => { });
        Assert.Single(_launched);
        Assert.Null(State.CurrentPause());
    }

    [Fact]
    public async Task A_helper_script_does_not_start_a_pool_that_another_update_still_holds()
    {
        StartPool(1);
        var other = new PoolUpdateCoordinator(_workspace, Options());
        var held = other.Pause(other.Running(), _ => { });
        var service = new UpdateService(_workspace, new UpdateOptions
        {
            Current = new AppVersion("0.9.0", "abc1234"),
            Runner = new Runner(this),
            Launcher = new Launcher(this),
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            ToolsFolder = Path.Combine(_temp, "tools"),
            ProcessPath = Path.Combine(_temp, "tools", "autopilot.exe"),
            RunsInPlace = false,
            OwnPid = 777,
            BuiltFrom = Path.Combine(_temp, "clone"),
        });

        await new PoolUpdateCoordinator(_workspace, Options()).ApplyAsync(service, Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.DoesNotContain("pool run", File.ReadAllText(Path.Combine(service.UpdatesFolder, "update.cmd")), StringComparison.Ordinal);
        Assert.NotNull(State.CurrentPause());
        _launched.Clear();
        other.Restore(held, _ => { });
        Assert.Single(_launched);
    }

    [Fact]
    public async Task The_self_update_does_not_lift_a_pause_another_update_still_holds()
    {
        StartPool(1);
        var other = new PoolUpdateCoordinator(_workspace, Options());
        var held = other.Pause(other.Running(), _ => { });
        var host = new SelfUpdateHost(_workspace, new SelfUpdateHostOptions
        {
            Repository = Path.Combine(_temp, "repo"),
            Runner = new Runner(this),
            Launcher = new Launcher(this),
            Killer = new Killer(this),
            IsProcessAlive = pid =>
            {
                for (var turns = 0; turns < 100 && _alive.Contains(PoolPid); turns++)
                {
                    _tick();
                }

                return _alive.Contains(pid);
            },
            Now = () => _clock,
            UiPort = 1,
            Scheduler = new NoScheduler(),
            StopUi = () => false,
        });
        var stop = new PoolStop([], ["shop"]);
        await host.StopPoolsAsync(_ => { }, default);

        host.ResumePools(stop, _ => { });

        Assert.NotNull(State.CurrentPause());
        other.Restore(held, _ => { });
        Assert.Null(State.CurrentPause());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_self_update_that_holds_a_pool_leaves_the_other_update_to_end_its_own_pause(bool scriptCanRun)
    {
        WriteStartScript();
        StartPool(1);
        if (!scriptCanRun)
        {
            File.WriteAllText(Path.Combine(_workspace.Root, "projects", "shop", "autopilot.json"), "{ not json");
        }

        var other = new PoolUpdateCoordinator(_workspace, Options());
        var held = other.Pause(other.Running(), _ => { });
        var self = new PoolUpdateCoordinator(_workspace, Options());
        var mine = self.Pause(self.Running(), _ => { });
        await other.WaitAsync(_ => { }, null, default);

        Assert.True(self.HoldIfStartScript(mine[0], _ => { }));

        Assert.NotNull(State.CurrentPause());
        other.Restore(held, _ => { });
        Assert.Null(State.CurrentPause());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pause_a_crashed_update_left_is_freed_by_the_next_update(bool poolStillRuns)
    {
        StartPool(1);
        var crashed = new PoolUpdateCoordinator(_workspace, new PoolUpdateOptions
        {
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            Launcher = new Launcher(this),
            Killer = new Killer(this),
            OwnPid = 555,
        });
        crashed.Pause(crashed.Running(), _ => { });
        if (!poolStillRuns)
        {
            await new PoolUpdateCoordinator(_workspace, Options()).WaitAsync(_ => { }, null, default);
        }

        await Update();

        Assert.Null(State.CurrentPause());
        Assert.Equal(poolStillRuns ? 1 : 0, _launched.Count);
    }

    // ---------- a script that was launched a moment ago ----------

    [Fact]
    public async Task An_update_does_not_report_a_restart_when_the_script_was_just_launched_and_no_pool_runs()
    {
        WriteStartScript();
        Assert.True(AutoStartWithScript().Started);
        _alive.Add(99);
        StartPool(1);

        var outcome = await Update();

        Assert.Single(_launched);
        Assert.False(Assert.Single(outcome.Pools).Restarted);
        Assert.Null(State.CurrentPause());
    }

    // ---------- a script that fails at once ----------

    [Fact]
    public async Task A_script_that_fails_at_once_holds_the_pool_with_its_exit_code()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        StartPool(1);
        File.WriteAllText(WriteStartScript(), "#!/bin/sh\nexit 3\n");
        var options = new PoolUpdateOptions
        {
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            Launcher = new DetachedProcessLauncher(),
            Killer = new Killer(this),
            Delay = (span, _) => { _clock += span; _tick(); return Task.CompletedTask; },
        };

        var outcome = await new PoolUpdateCoordinator(_workspace, options).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        Assert.False(Assert.Single(outcome.Pools).Restarted);
        Assert.True(PoolStateStore.IsHeldStart(State.CurrentPause()));
        Assert.Contains("code 3", State.CurrentPause()!.Reason, StringComparison.Ordinal);
    }

    // ---------- a real launch ----------

    [Fact]
    public async Task A_real_script_that_echoes_under_set_e_runs_to_its_end_and_its_output_is_kept_nowhere()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        StartPool(1);
        var script = WriteStartScript();
        var marker = Path.Combine(_temp, "ran");
        File.WriteAllText(script, "#!/bin/sh\nset -e\nexport TEST_DB=s3cr3t-value-7731\necho \"$TEST_DB\"\necho \"$TEST_DB\" >&2\n"
            + "if [ /dev/fd/1 -ef /dev/null ] && [ /dev/fd/2 -ef /dev/null ]; then out=nowhere; else out=somewhere; fi\n"
            + $"if [ . -ef '{Path.Combine(_temp, "repo")}' ]; then at=repo; else at=\"$PWD\"; fi\n" // the same folder: on macOS the temp folder is a link
            + $"printf '%s %s' \"$out\" \"$at\" > '{marker}.tmp'\nmv '{marker}.tmp' '{marker}'\n");
        var options = new PoolUpdateOptions
        {
            IsProcessAlive = _alive.Contains,
            Now = () => _clock,
            Launcher = new DetachedProcessLauncher(),
            Killer = new Killer(this),
            Delay = (span, _) => { _clock += span; _tick(); return Task.CompletedTask; },
        };

        await new PoolUpdateCoordinator(_workspace, options).ApplyAsync(Service(), Info(), null, PoolUpdateMode.Wait, null, null, default);

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!File.Exists(marker))
        {
            await Task.Delay(20, safety.Token); // pause-allowed: polls for the file the started script writes
        }

        Assert.Equal("nowhere repo", File.ReadAllText(marker));
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(_workspace.Root, "*", SearchOption.AllDirectories).Where(f => f != script))
        {
            Assert.DoesNotContain("s3cr3t-value-7731", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    // ---------- Windows: the helper script and the start script ----------

    private static string HelperFor(string path) =>
        UpdateService.Script("1.0.0", @"D:\u\1.0.0", null, new UpdateRestart(string.Empty, [], null, [new PoolRunCommand(0, path, [], @"D:\r%x%", IsStartScript: true)]), 7, @"D:\u\update.log");

    [Fact]
    public void The_helper_script_keeps_a_start_script_from_looking_up_bare_names_in_the_repository()
    {
        var script = HelperFor(@"D:\ws\start.cmd");

        var set = script.IndexOf("set \"NoDefaultCurrentDirectoryInExePath=1\"", StringComparison.Ordinal);
        var start = script.IndexOf("start \"\" \"D:\\ws\\start.cmd\"", StringComparison.Ordinal);
        var unset = script.IndexOf("set \"NoDefaultCurrentDirectoryInExePath=\"", StringComparison.Ordinal);
        Assert.True(set >= 0 && set < start && start < unset, script);
    }

    [Fact]
    public void The_helper_script_escapes_percent_and_keeps_an_ampersand_quoted()
    {
        var script = HelperFor(@"D:\a & b%y%\start.cmd");

        Assert.Contains("start \"\" \"%ComSpec%\" /d /c @\"D:\\a & b%%y%%\\start.cmd\"\r\n", script, StringComparison.Ordinal);
        Assert.Contains("pushd \"D:\\r%%x%%\"", script, StringComparison.Ordinal);
    }

    private sealed class NoScheduler : IScheduler
    {
        public string Description => "no scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(false);
    }
}
