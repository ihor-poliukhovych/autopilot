using Autopilot.Core.SelfUpdate;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.SelfUpdate;

/// <summary>The self-update against a fake host: nothing is built, stopped or started for real (ADR 0067).</summary>
public sealed class PoolSelfUpdaterTests : IDisposable
{
    private const string Head = "9f8e7d6c5b4a39281706f5e4d3c2b1a098765432";
    private const string NewSha = "9f8e7d6";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Fake _host;
    private readonly SelfUpdateStore _store;
    private readonly string _current;
    private DateTimeOffset _clock = DateTimeOffset.UtcNow;

    public PoolSelfUpdaterTests()
    {
        _current = Path.Combine(_temp, "apps", "app-7c5798e");
        Directory.CreateDirectory(_current);
        var workspace = new Workspace.Workspace(Path.Combine(_temp, "ws"));
        _store = new SelfUpdateStore(workspace.Root, new WorkspaceSettings(workspace));
        _host = new Fake(this);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Exe => OperatingSystem.IsWindows() ? "autopilot.exe" : "autopilot";

    private string NewFolder => Path.Combine(_temp, "apps", "app-" + NewSha);

    private PoolSelfUpdater Updater() => new(_host, _store, new SelfUpdateOptions
    {
        CurrentFolder = _current,
        CurrentSha = "7c5798e",
        Now = () => _clock,
        Delay = (span, _) => { _clock += span; return Task.CompletedTask; },
    });

    private sealed class Fake(PoolSelfUpdaterTests owner) : ISelfUpdateHost
    {
        public readonly List<string> Events = [];
        public string? Remote = Head;
        public CiState Ci = CiState.Green;
        public bool LocalOk = true;
        public int MigrationOfNew = 26;
        public bool StopWorks = true;
        public bool NewHealthy = true;
        public bool OldHealthy = true;
        public bool UiRuns = true;

        public int CurrentMigrationVersion => 26;

        public Task<string?> FetchRemoteHeadAsync(CancellationToken ct) => Task.FromResult(Remote);

        public Task<CiState> CiStateAsync(string sha, CancellationToken ct) => Task.FromResult(Ci);

        public Task<bool> VerifyLocallyAsync(string sha, Action<string> log, CancellationToken ct) { Events.Add("verify-local"); return Task.FromResult(LocalOk); }

        public Task<int> MigrationVersionAsync(string sha, CancellationToken ct) => Task.FromResult(MigrationOfNew);

        public Task<bool> PublishAsync(string sha, string folder, Action<string> log, CancellationToken ct)
        {
            Events.Add("publish " + folder);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, owner.Exe), "exe");
            return Task.FromResult(true);
        }

        public Task<PoolStop?> StopPoolsAsync(Action<string> log, CancellationToken ct)
        {
            Events.Add("stop-pools");
            return Task.FromResult<PoolStop?>(StopWorks ? new PoolStop([new PoolRunCommand(10, "old.exe", ["pool", "run", "--project", "p"], "w")], ["p"]) : null);
        }

        public void ResumePools(PoolStop stop, Action<string> log) => Events.Add("resume");

        public Task<bool> StopUiAsync(Action<string> log, CancellationToken ct) { Events.Add("stop-ui"); return Task.FromResult(UiRuns); }

        public StartedProcess StartPool(string exe, PoolRunCommand command, Action<string> log) { Events.Add("start-pool " + Path.GetFileName(Path.GetDirectoryName(exe))); return new StartedProcess(Path.GetDirectoryName(exe)!.EndsWith(NewSha, StringComparison.Ordinal) ? 2 : 1, "pool"); }

        public StartedProcess StartUi(string exe, Action<string> log) { Events.Add("start-ui " + Path.GetFileName(Path.GetDirectoryName(exe))); return new StartedProcess(Path.GetDirectoryName(exe)!.EndsWith(NewSha, StringComparison.Ordinal) ? 2 : 1, "ui"); }

        public void Stop(IEnumerable<StartedProcess> processes, Action<string> log) => Events.Add("kill " + string.Join(',', processes.Select(p => p.Pid)));

        public Task<bool> IsHealthyAsync(IReadOnlyList<StartedProcess> started, bool uiExpected, DateTimeOffset since, CancellationToken ct) =>
            Task.FromResult(started.All(s => s.Pid == 2 ? NewHealthy : OldHealthy));

        public Task<int> RepointSchedulesAsync(string exe, Action<string> log, CancellationToken ct) { Events.Add("repoint " + Path.GetFileName(Path.GetDirectoryName(exe))); return Task.FromResult(5); }

        public void RecordEvent(string text) => Events.Add("event");
    }

    [Fact]
    public async Task Does_nothing_when_off()
    {
        var outcome = await Updater().RunAsync(false, default);
        Assert.Equal(SelfUpdateResult.Off, outcome.Result);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public void Is_off_by_default_and_on_when_set()
    {
        Assert.False(_store.Enabled);
        _store.SetEnabled(true);
        Assert.True(_store.Enabled);
    }

    [Fact]
    public async Task No_update_when_main_is_the_running_build()
    {
        _store.SetEnabled(true);
        _host.Remote = "7c5798e" + new string('0', 33);
        Assert.Equal(SelfUpdateResult.UpToDate, (await Updater().RunAsync(false, default)).Result);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public async Task No_update_when_ci_is_not_green()
    {
        _store.SetEnabled(true);
        _host.Ci = CiState.NotGreen;
        Assert.Equal(SelfUpdateResult.NotGreen, (await Updater().RunAsync(false, default)).Result);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public async Task Unknown_ci_needs_a_passing_local_build_and_test()
    {
        _store.SetEnabled(true);
        _host.Ci = CiState.Unknown;
        _host.LocalOk = false;
        Assert.Equal(SelfUpdateResult.NotGreen, (await Updater().RunAsync(false, default)).Result);
        Assert.Equal(["verify-local"], _host.Events);

        _host.Events.Clear();
        _host.LocalOk = true;
        Assert.Equal(SelfUpdateResult.Switched, (await Updater().RunAsync(false, default)).Result);
    }

    [Fact]
    public async Task Check_only_builds_and_stops_nothing()
    {
        _store.SetEnabled(true);
        var outcome = await Updater().RunAsync(true, default);
        Assert.Contains("Would update", outcome.Message, StringComparison.Ordinal);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public async Task Builds_into_a_new_folder_next_to_the_running_build_and_stops_the_pool_before_starting_the_new_one()
    {
        _store.SetEnabled(true);
        var outcome = await Updater().RunAsync(false, default);
        Assert.Equal(SelfUpdateResult.Switched, outcome.Result);
        Assert.True(File.Exists(Path.Combine(NewFolder, Exe)));
        Assert.Empty(Directory.GetFiles(_current)); // the running build was not touched
        var events = _host.Events;
        Assert.Equal("publish " + NewFolder, events[0]);
        Assert.True(events.IndexOf("stop-pools") < events.IndexOf("start-pool app-" + NewSha));
        Assert.True(events.IndexOf("stop-ui") < events.IndexOf("start-ui app-" + NewSha));
        Assert.DoesNotContain(events, e => e.EndsWith("app-7c5798e", StringComparison.Ordinal) && e.StartsWith("start", StringComparison.Ordinal));
        Assert.Equal(SelfUpdatePhase.Done, _store.Read()!.Phase);
    }

    [Fact]
    public async Task Repoints_the_schedules_to_the_new_build_after_it_is_healthy()
    {
        _store.SetEnabled(true);
        await Updater().RunAsync(false, default);
        Assert.Contains("repoint app-" + NewSha, _host.Events);
        Assert.True(_host.Events.IndexOf("repoint app-" + NewSha) > _host.Events.IndexOf("start-ui app-" + NewSha));
        Assert.Contains("event", _host.Events);
        Assert.Null(_store.Alert);
    }

    [Fact]
    public async Task Does_not_start_anything_when_the_pools_do_not_stop()
    {
        _store.SetEnabled(true);
        _host.StopWorks = false;
        Assert.Equal(SelfUpdateResult.CouldNotStop, (await Updater().RunAsync(false, default)).Result);
        Assert.DoesNotContain(_host.Events, e => e.StartsWith("start", StringComparison.Ordinal));
        Assert.Equal(SelfUpdatePhase.Idle, _store.Read()!.Phase);
    }

    [Fact]
    public async Task Rolls_back_to_the_old_build_when_the_new_one_is_not_healthy_and_no_migration_ran()
    {
        _store.SetEnabled(true);
        _host.MigrationOfNew = 26;
        _host.NewHealthy = false;
        var outcome = await Updater().RunAsync(false, default);
        Assert.Equal(SelfUpdateResult.RolledBack, outcome.Result);
        var events = _host.Events;
        Assert.True(events.IndexOf("kill 2,2") >= 0 || events.Any(e => e.StartsWith("kill 2", StringComparison.Ordinal)));
        Assert.Contains("start-pool app-7c5798e", events);
        Assert.Contains("resume", events);
        Assert.DoesNotContain(events, e => e.StartsWith("repoint", StringComparison.Ordinal));
        Assert.NotNull(_store.Alert);
        Assert.Equal(SelfUpdatePhase.RolledBack, _store.Read()!.Phase);

        // The same commit is not tried again, and the alert holds the next run until a person clears it.
        Assert.Equal(SelfUpdateResult.NeedsPerson, (await Updater().RunAsync(false, default)).Result);
        _store.ClearAlert();
        Assert.Equal(SelfUpdateResult.UpToDate, (await Updater().RunAsync(false, default)).Result);
    }

    [Fact]
    public async Task A_migration_blocks_the_rollback_and_leaves_one_alert_instead_of_looping()
    {
        _store.SetEnabled(true);
        _host.MigrationOfNew = 27;
        _host.NewHealthy = false;
        var dbPath = Path.Combine(_store.WorkspaceRoot, Workspace.Workspace.DatabaseFileName);
        var backup = Workspace.Workspace.BackupPath(dbPath, 26, 27);
        Directory.CreateDirectory(_store.WorkspaceRoot);
        File.WriteAllText(backup, "x");
        var outcome = await Updater().RunAsync(false, default);
        Assert.Equal(SelfUpdateResult.MigrationBlocked, outcome.Result);
        Assert.Contains(backup, outcome.Message, StringComparison.Ordinal);
        Assert.Contains(backup, _store.Alert, StringComparison.Ordinal);
        Assert.DoesNotContain("start-pool app-7c5798e", _host.Events);
        Assert.DoesNotContain("resume", _host.Events);
        Assert.Contains("migration", _store.Alert, StringComparison.Ordinal);
        Assert.Equal(SelfUpdatePhase.Blocked, _store.Read()!.Phase);
        var count = _host.Events.Count;
        Assert.Equal(SelfUpdateResult.NeedsPerson, (await Updater().RunAsync(false, default)).Result);
        Assert.Equal(count, _host.Events.Count);
    }

    [Fact]
    public async Task Reports_failed_when_the_old_build_does_not_start_again_either()
    {
        _store.SetEnabled(true);
        _host.NewHealthy = false;
        _host.OldHealthy = false;
        Assert.Equal(SelfUpdateResult.Failed, (await Updater().RunAsync(false, default)).Result);
        Assert.NotNull(_store.Alert);
        Assert.DoesNotContain("resume", _host.Events);
    }

    [Fact]
    public async Task Only_one_update_is_in_flight()
    {
        _store.SetEnabled(true);
        _store.Write(new SelfUpdateState(SelfUpdatePhase.Stopping, "7c5798e", "abcdef0", null, false, _clock));
        Assert.Equal(SelfUpdateResult.InFlight, (await Updater().RunAsync(false, default)).Result);
        Assert.Empty(_host.Events);

        // A phase from a process that is long gone does not hold the update for ever.
        _store.Write(new SelfUpdateState(SelfUpdatePhase.Stopping, "7c5798e", "abcdef0", null, false, _clock - TimeSpan.FromHours(7)));
        Assert.Equal(SelfUpdateResult.Switched, (await Updater().RunAsync(false, default)).Result);
    }

    [Fact]
    public async Task Never_publishes_over_an_existing_unfinished_folder()
    {
        _store.SetEnabled(true);
        Directory.CreateDirectory(NewFolder);
        Assert.Equal(SelfUpdateResult.BuildFailed, (await Updater().RunAsync(false, default)).Result);
        Assert.DoesNotContain(_host.Events, e => e.StartsWith("publish", StringComparison.Ordinal));
        Assert.DoesNotContain("stop-pools", _host.Events);
    }

    [Fact]
    public async Task The_log_has_every_step()
    {
        _store.SetEnabled(true);
        await Updater().RunAsync(false, default);
        var log = File.ReadAllText(_store.LogPath);
        Assert.Contains("Self-update 7c5798e -> " + NewSha, log, StringComparison.Ordinal);
        Assert.Contains("Switched to " + NewSha, log, StringComparison.Ordinal);
    }

    // ---------- the package feed (the default source, ADR 0196) ----------

    private PoolSelfUpdater FeedUpdater(string running) => new(_host, _store, new SelfUpdateOptions
    {
        CurrentFolder = _current,
        CurrentSha = running,
        Source = UpdateSource.Feed,
        Now = () => _clock,
        Delay = (span, _) => { _clock += span; return Task.CompletedTask; },
    });

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.0.0", "2.0.0")]
    [InlineData("1.1.0", "1.2.0-main.9")]
    public async Task A_feed_build_is_up_to_date_when_the_newest_release_is_not_newer(string release, string running)
    {
        _store.SetEnabled(true);
        _host.Remote = release;

        Assert.Equal(SelfUpdateResult.UpToDate, (await FeedUpdater(running).RunAsync(false, default)).Result);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public async Task A_newer_release_is_built_into_app_version_next_to_the_running_build_and_named_in_full()
    {
        _store.SetEnabled(true);
        _host.Remote = "10.10.100";
        var folder = Path.Combine(_temp, "apps", "app-10.10.100");

        var outcome = await FeedUpdater("1.0.0").RunAsync(false, default);

        Assert.Equal(SelfUpdateResult.Switched, outcome.Result);
        Assert.Equal("The pool now runs 10.10.100.", outcome.Message);
        Assert.Equal("publish " + folder, _host.Events[0]);
        Assert.Contains("Self-update 1.0.0 -> 10.10.100", File.ReadAllText(_store.LogPath), StringComparison.Ordinal);
    }

    private sealed class Versions(string json) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class Installer(int exitCode) : IUpdateRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
        {
            Calls.Add([file, .. arguments]);
            return Task.FromResult(new RunOutcome(exitCode, "installing"));
        }
    }

    [Fact]
    public async Task The_feed_host_reads_the_newest_release_installs_it_into_its_folder_and_asks_neither_git_nor_ci()
    {
        var versions = new Versions("{\"versions\":[\"1.0.0\",\"1.2.0\",\"1.3.0-main.4\"]}");
        var runner = new Installer(0);
        var feed = new FeedSelfUpdateHost(_host, new PackageFeed(new HttpClient(versions), new PackageFeedOptions { VersionsUrl = "https://feed.test/v.json" }), runner, _temp);
        var folder = Path.Combine(_temp, "apps", "app-1.2.0");
        var log = new List<string>();

        Assert.Equal("1.2.0", await feed.FetchRemoteHeadAsync(default));
        Assert.Equal(CiState.Green, await feed.CiStateAsync("1.2.0", default));
        Assert.True(await feed.MigrationVersionAsync("1.2.0", default) > feed.CurrentMigrationVersion); // unknown beforehand: no way back
        Assert.True(await feed.PublishAsync("1.2.0", folder, log.Add, default));

        Assert.Equal(["https://feed.test/v.json"], versions.Requests);
        Assert.Equal(["dotnet", "tool", "install", "Autopilot", "--tool-path", folder, "--version", "1.2.0", "--add-source", PackageFeedOptions.SourceUrl], Assert.Single(runner.Calls));
        Assert.Equal(["installing"], log);
        Assert.Empty(_host.Events);
    }

    [Fact]
    public async Task A_failed_install_of_the_release_is_a_failed_build()
    {
        var feed = new FeedSelfUpdateHost(_host, new PackageFeed(new HttpClient(new Versions("{}"))), new Installer(1), _temp);

        Assert.False(await feed.PublishAsync("1.2.0", Path.Combine(_temp, "apps", "app-1.2.0"), _ => { }, default));
    }

    [Fact]
    public async Task The_other_steps_of_the_feed_host_are_those_of_the_inner_host()
    {
        var feed = new FeedSelfUpdateHost(_host, new PackageFeed(new HttpClient(new Versions("{}"))), new Installer(0), _temp);

        await feed.StopPoolsAsync(_ => { }, default);
        await feed.RepointSchedulesAsync(Path.Combine(_current, Exe), _ => { }, default);

        Assert.Equal(["stop-pools", "repoint app-7c5798e"], _host.Events);
    }
}
