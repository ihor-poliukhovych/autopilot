using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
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

    private UpdateService Service() => new(_workspace, new UpdateOptions
    {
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
        Assert.Equal(Path.Combine(_temp, "repo"), started.Cwd);
        var pool = Assert.Single(outcome.Pools);
        Assert.True(pool.Restarted);
        var log = PoolUpdateCoordinator.ReadLog(Service());
        Assert.Contains(log, l => l.StartsWith("Paused the pool of project shop", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("Waiting for 3 running agents", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("Started the pool run of project shop again", StringComparison.Ordinal));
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

    private string WriteStartScript(string setting = "start-pool.sh")
    {
        Directory.CreateDirectory(StartScriptsFolder);
        File.WriteAllText(Path.Combine(StartScriptsFolder, "autopilot.json"), System.Text.Json.JsonSerializer.Serialize(new { pool = new { startCommand = setting } }));
        var path = Path.Combine(StartScriptsFolder, setting.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        return path;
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
}
