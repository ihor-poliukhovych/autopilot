using System.Net;
using System.Text.Json;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Updates;

/// <summary>The check against a fake commits feed and the update with a fake git and dotnet, in a temporary workspace.</summary>
public sealed class UpdateServiceTests : IDisposable
{
    private const string HeadUrl = "https://feed.test/commits/main";
    private const string CompareBase = "https://feed.test/compare/";
    private const string VersionsUrl = "https://feed.test/nuget/autopilot/index.json";
    private const string Head = "9f8e7d6c5b4a39281706f5e4d3c2b1a098765432";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly FakeFeed _feed = new();
    private readonly FakeRunner _runner = new();
    private readonly FakeLauncher _launcher = new();
    private readonly HashSet<int> _alive = [];
    private readonly FakeLister _lister = new();

    public UpdateServiceTests()
    {
        Directory.CreateDirectory(Path.Combine(Clone, ".git"));
        _runner.Answer = Healthy;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    // ---------- fakes ----------

    private sealed class FakeFeed : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = [];

        public List<HttpRequestMessage> Requests { get; } = [];

        public Exception? Failure { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.FromResult(Routes.TryGetValue(request.RequestUri!.ToString(), out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class FakeRunner : IUpdateRunner
    {
        /// <summary>Every call as program followed by its arguments.</summary>
        public List<string[]> Calls { get; } = [];

        public Func<string[], RunOutcome> Answer { get; set; } = _ => new RunOutcome(0, "ok");

        public Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
        {
            string[] call = [file, .. arguments];
            Calls.Add(call);
            return Task.FromResult(Answer(call));
        }

        public bool Ran(string file, string firstArgument) => Calls.Any(c => c[0] == file && c.Length > 1 && c[1] == firstArgument);
    }

    /// <summary>The other Autopilot programs of the install, one answer per look; the last answer repeats.</summary>
    private sealed class FakeLister : IInstallProcessLister
    {
        public List<InstallProcess[]> Looks { get; } = [];

        public int Calls { get; private set; }

        public Task<IReadOnlyList<InstallProcess>> ListAsync(string toolsFolder, CancellationToken ct)
        {
            var look = Looks.Count == 0 ? [] : Looks[Math.Min(Calls, Looks.Count - 1)];
            Calls++;
            return Task.FromResult<IReadOnlyList<InstallProcess>>(look);
        }
    }

    private sealed class FakeLauncher : IJobLauncher
    {
        public List<(string File, string[] Arguments)> Launched { get; } = [];

        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Launched.Add((fileName, [.. arguments]));
            return 1;
        }
    }

    /// <summary>A clean clone on main with a working git and dotnet.</summary>
    private static RunOutcome Healthy(string[] call) => call switch
    {
        ["git", "status", ..] => new RunOutcome(0, string.Empty),
        ["git", "ls-files", ..] => new RunOutcome(0, string.Empty),
        ["git", "rev-parse", ..] => new RunOutcome(0, "main\n"),
        ["git", "rev-list", ..] => new RunOutcome(0, "1234\n"),
        ["dotnet", "tool", "list", ..] => new RunOutcome(0, "Package Id   Version   Commands\nautopilot    0.9.0     autopilot\n"),
        _ => new RunOutcome(0, "ok"),
    };

    // ---------- helpers ----------

    private string Clone => Path.Combine(_temp, "clone");

    private string ToolsFolder => Path.Combine(_temp, "tools");

    private Workspace.Workspace NewWorkspace() => new(Path.Combine(_temp, "ws"));

    private UpdateService Service(Workspace.Workspace? workspace = null, string? commit = "abc1234", bool inPlace = true, bool globalTool = true, DateTimeOffset? now = null, string? clone = null, UpdateSource source = UpdateSource.Clone) =>
        new(workspace ?? NewWorkspace(), new UpdateOptions
        {
            Source = source,
            Packages = new PackageFeedOptions { VersionsUrl = VersionsUrl },
            Current = new AppVersion("0.9.0", commit),
            Feed = new CommitFeedOptions { HeadUrl = HeadUrl, CompareUrl = CompareBase + "{base}...{head}", CompareWebUrl = "https://feed.test/web/{base}...{head}" },
            Http = new HttpClient(_feed),
            Runner = _runner,
            Launcher = _launcher,
            IsProcessAlive = _alive.Contains,
            Processes = _lister,
            Delay = (_, _) => Task.CompletedTask,
            ToolsFolder = ToolsFolder,
            ProcessPath = globalTool ? Path.Combine(ToolsFolder, "autopilot.exe") : Path.Combine(_temp, "elsewhere", "autopilot.exe"),
            RunsInPlace = inPlace,
            OwnPid = 777,
            BuiltFrom = clone ?? Clone,
            Now = () => now ?? new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero),
        });

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };

    /// <summary>Main is at <see cref="Head"/>, two commits ahead of abc1234.</summary>
    private void MainIsAhead()
    {
        _feed.Routes[HeadUrl] = () => Json(new { sha = Head, commit = new { message = "fix: third\n\nbody" } });
        _feed.Routes[$"{CompareBase}abc1234...{Head}"] = () => Json(new
        {
            status = "ahead",
            ahead_by = 2,
            commits = new object[]
            {
                new { sha = "1111111aaaa", commit = new { message = "feat: first" } },
                new { sha = Head, commit = new { message = "fix: third" } },
            },
        });
    }

    private void MainIsAt(string sha) => _feed.Routes[HeadUrl] = () => Json(new { sha, commit = new { message = "x" } });

    private static UpdateInfo Info() => new(Head, 2, [new CommitLine("9f8e7d6", "fix: third")], "https://feed.test/web/abc1234...9f8e7d6");

    private void RegisterProject(Workspace.Workspace workspace, string key = "shop")
    {
        var repo = Path.Combine(_temp, "repo-" + key);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject(key, repo));
    }

    private void StorePackage(string version)
    {
        var folder = Path.Combine(ToolsFolder, ".store", "autopilot", version, "autopilot", version);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"autopilot.{version}.nupkg"), "old package");
    }

    private string UpdatesFolder(Workspace.Workspace w) => Path.Combine(w.Root, "updates");

    // ---------- the check ----------

    [Fact]
    public async Task Commits_behind_main_are_found_newest_first_with_a_link_to_the_comparison()
    {
        MainIsAhead();

        var status = await Service().StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.Available, status.Outcome);
        Assert.Equal(2, status.Latest!.Behind);
        Assert.Equal("9f8e7d6", status.Latest.HeadShort);
        Assert.Equal(["fix: third", "feat: first"], status.Latest.Commits.Select(c => c.Subject));
        Assert.Equal("https://feed.test/web/abc1234...9f8e7d6", status.Latest.CompareUrl);
        Assert.Equal("0.9.0 (abc1234)", status.Current.Display);
    }

    [Fact]
    public async Task The_same_commit_is_up_to_date()
    {
        MainIsAt("abc1234def5678abc1234def5678abc1234def56");

        var status = await Service().StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.UpToDate, status.Outcome);
        Assert.Null(status.Latest);
        Assert.Single(_feed.Requests);
    }

    [Fact]
    public async Task A_build_that_is_ahead_of_main_has_nothing_to_install()
    {
        _feed.Routes[HeadUrl] = () => Json(new { sha = Head, commit = new { message = "x" } });
        _feed.Routes[$"{CompareBase}abc1234...{Head}"] = () => Json(new { status = "behind", ahead_by = 0, commits = Array.Empty<object>() });

        Assert.Equal(UpdateOutcome.UpToDate, (await Service().StatusAsync(force: true, default)).Outcome);
    }

    [Fact]
    public async Task A_commit_github_does_not_know_still_shows_that_main_differs()
    {
        _feed.Routes[HeadUrl] = () => Json(new { sha = Head, commit = new { message = "fix: third" } });

        var status = await Service().StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.Available, status.Outcome);
        Assert.Null(status.Latest!.Behind);
        Assert.Equal("fix: third", Assert.Single(status.Latest.Commits).Subject);
    }

    [Fact]
    public async Task A_build_without_a_commit_cannot_compare_and_asks_nothing()
    {
        MainIsAhead();

        var status = await Service(commit: null).StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.Unknown, status.Outcome);
        Assert.Empty(_feed.Requests);
    }

    [Fact]
    public async Task Offline_is_silence_not_an_error()
    {
        _feed.Failure = new HttpRequestException("no network");

        var status = await Service().StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.Unknown, status.Outcome);
        Assert.Null(status.Latest);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_rate_limited_or_broken_feed_is_silence_too(HttpStatusCode code)
    {
        _feed.Routes[HeadUrl] = () => new HttpResponseMessage(code);

        Assert.Equal(UpdateOutcome.Unknown, (await Service().StatusAsync(force: true, default)).Outcome);
    }

    [Fact]
    public async Task A_garbled_answer_is_silence_too()
    {
        _feed.Routes[HeadUrl] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not json</html>") };

        Assert.Equal(UpdateOutcome.Unknown, (await Service().StatusAsync(force: true, default)).Outcome);
    }

    [Fact]
    public async Task Offline_keeps_what_the_last_check_found()
    {
        var workspace = NewWorkspace();
        MainIsAhead();
        await Service(workspace).StatusAsync(force: true, default);
        _feed.Failure = new HttpRequestException("no network");

        var status = await Service(workspace).StatusAsync(force: true, default);

        Assert.Equal(2, status.Latest!.Behind);
    }

    [Fact]
    public async Task The_check_sends_plain_requests_and_nothing_about_the_person_or_the_project()
    {
        var workspace = NewWorkspace();
        RegisterProject(workspace, "secret-project");
        MainIsAhead();

        await Service(workspace).StatusAsync(force: true, default);

        Assert.Equal([HeadUrl, $"{CompareBase}abc1234...{Head}"], _feed.Requests.Select(r => r.RequestUri!.ToString()));
        foreach (var request in _feed.Requests)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("autopilot-update-check", request.Headers.UserAgent.ToString());
            Assert.DoesNotContain(Environment.UserName, request.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-project", request.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(_temp, request.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task With_the_check_turned_off_nothing_is_sent()
    {
        MainIsAhead();
        var service = Service();
        service.Settings.SetEnabled(false);

        var status = await service.StatusAsync(force: false, default);

        Assert.Empty(_feed.Requests);
        Assert.False(status.CheckEnabled);
        Assert.Null(status.Latest);
        Assert.Null(status.Outcome);
    }

    [Fact]
    public async Task The_daily_check_asks_at_most_once_a_day()
    {
        var workspace = NewWorkspace();
        MainIsAt("abc1234def");
        var start = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        await Service(workspace, now: start).StatusAsync(force: false, default);
        await Service(workspace, now: start.AddHours(23)).StatusAsync(force: false, default);
        Assert.Single(_feed.Requests);

        await Service(workspace, now: start.AddHours(25)).StatusAsync(force: false, default);
        Assert.Equal(2, _feed.Requests.Count);
    }

    [Fact]
    public async Task A_failed_check_also_counts_for_the_day_so_offline_does_not_retry_on_every_page()
    {
        var workspace = NewWorkspace();
        _feed.Failure = new HttpRequestException("no network");
        var start = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        await Service(workspace, now: start).StatusAsync(force: false, default);
        await Service(workspace, now: start.AddMinutes(5)).StatusAsync(force: false, default);

        Assert.Single(_feed.Requests);
    }

    [Fact]
    public async Task The_button_checks_at_once_even_when_the_daily_check_is_off()
    {
        MainIsAhead();
        var service = Service();
        service.Settings.SetEnabled(false);

        var status = await service.StatusAsync(force: true, default);

        Assert.Equal(2, status.Latest!.Behind);
    }

    [Fact]
    public async Task A_stored_finding_that_the_installed_build_has_caught_up_with_is_dropped()
    {
        var workspace = NewWorkspace();
        MainIsAhead();
        await Service(workspace).StatusAsync(force: true, default);

        Assert.Null(Service(workspace, commit: "9f8e7d6").Snapshot().Latest);
    }

    [Fact]
    public async Task A_finding_made_for_another_build_is_not_offered_to_a_newer_one()
    {
        var workspace = NewWorkspace();
        MainIsAhead();
        await Service(workspace).StatusAsync(force: true, default);

        Assert.Null(Service(workspace, commit: "fff9999").Snapshot().Latest);
    }

    [Fact]
    public async Task A_new_build_checks_again_at_once_and_offline_asks_only_once()
    {
        var workspace = NewWorkspace();
        MainIsAhead();
        await Service(workspace).StatusAsync(force: false, default);
        _feed.Requests.Clear();
        _feed.Failure = new HttpRequestException("no network");

        var first = await Service(workspace, commit: "fff9999").StatusAsync(force: false, default);
        await Service(workspace, commit: "fff9999").StatusAsync(force: false, default);

        Assert.Null(first.Latest);
        Assert.Single(_feed.Requests);
    }

    // ---------- the package feed (the default source) ----------

    [Fact]
    public async Task The_default_source_is_the_package_feed()
    {
        Assert.Equal(UpdateSource.Feed, new UpdateOptions().Source);
        Assert.Equal(UpdateSource.Feed, new UpdateService(NewWorkspace(), new UpdateOptions()).Source);
        Assert.Equal(UpdateSource.Clone, new UpdateService(NewWorkspace(), new UpdateOptions(), UpdateSource.Clone).Source);
        await Task.CompletedTask;
    }

    // ---------- the source rule shared by autopilot update, the UI banner and pool self-update (issue 670) ----------

    /// <summary>A service that chooses its own source, as the UI does: no source given, the default options.</summary>
    private UpdateService Chosen(string number, Workspace.Workspace? workspace = null, string? commit = "abc1234") =>
        new(workspace ?? NewWorkspace(), new UpdateOptions
        {
            Packages = new PackageFeedOptions { VersionsUrl = VersionsUrl },
            Current = new AppVersion(number, commit),
            Feed = new CommitFeedOptions { HeadUrl = HeadUrl, CompareUrl = CompareBase + "{base}...{head}", CompareWebUrl = "https://feed.test/web/{base}...{head}" },
            Http = new HttpClient(_feed),
            Runner = _runner,
            Launcher = _launcher,
            IsProcessAlive = _alive.Contains,
            Processes = _lister,
            Delay = (_, _) => Task.CompletedTask,
            ToolsFolder = ToolsFolder,
            ProcessPath = Path.Combine(ToolsFolder, "autopilot.exe"),
            RunsInPlace = true,
            BuiltFrom = Clone,
            Now = () => new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero),
        });

    [Theory]
    [InlineData("1.0.0", UpdateSource.Feed, null, false, UpdateSource.Feed)]
    [InlineData("1.0.0", UpdateSource.Feed, null, true, UpdateSource.Clone)]
    [InlineData("1.0.0", UpdateSource.Feed, "D:/clone", false, UpdateSource.Clone)]
    [InlineData("1.0.0", UpdateSource.Feed, "", false, UpdateSource.Feed)]
    [InlineData("1.0.0-main.1942", UpdateSource.Feed, null, false, UpdateSource.Clone)]
    [InlineData("1.0.0-rc.1", UpdateSource.Feed, null, false, UpdateSource.Feed)]
    [InlineData("1.0.0", UpdateSource.Clone, null, false, UpdateSource.Clone)]
    public void The_source_is_the_feed_unless_the_clone_is_asked_for_chosen_or_the_build_came_from_one(string number, UpdateSource configured, string? remembered, bool fromClone, UpdateSource expected) =>
        Assert.Equal(expected, UpdateService.ChooseSource(new AppVersion(number, "abc1234"), configured, remembered, fromClone));

    [Fact]
    public async Task A_feed_install_is_offered_the_newest_release_by_version_and_asks_only_the_feed()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "0.9.0", "1.0.0", "1.9.0-main.3" } });
        var service = Chosen("0.9.0");

        var status = await service.StatusAsync(force: true, default);

        Assert.Equal(UpdateSource.Feed, status.Source);
        Assert.Equal(UpdateOutcome.Available, status.Outcome);
        Assert.True(status.Latest!.IsRelease);
        Assert.Equal("1.0.0", status.Latest.Head);
        Assert.Equal("1.0.0", status.Latest.HeadShort);
        Assert.Empty(status.Latest.Commits);
        Assert.Equal("https://github.com/ihor-poliukhovych/autopilot/releases/tag/v1.0.0", status.Latest.CompareUrl);
        Assert.Equal([VersionsUrl], _feed.Requests.Select(r => r.RequestUri!.ToString()));
    }

    [Fact]
    public async Task A_long_release_number_is_not_cut_like_a_commit()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "10.10.100" } });

        var status = await Chosen("1.0.0").StatusAsync(force: true, default);

        Assert.Equal("10.10.100", status.Latest!.HeadShort);
    }

    [Fact]
    public async Task A_feed_install_on_the_newest_release_has_nothing_to_update()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "1.0.0" } });

        var status = await Chosen("1.0.0").StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.UpToDate, status.Outcome);
        Assert.Null(status.Latest);
    }

    [Fact]
    public async Task An_unreachable_feed_is_silence_and_keeps_the_last_finding()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "1.0.0" } });
        var workspace = NewWorkspace();
        await Chosen("0.9.0", workspace).StatusAsync(force: true, default);
        _feed.Failure = new HttpRequestException("offline");

        var status = await Chosen("0.9.0", workspace).StatusAsync(force: true, default);

        Assert.Equal(UpdateOutcome.Unknown, status.Outcome);
        Assert.Equal("1.0.0", status.Latest!.Head);
    }

    [Fact]
    public async Task The_daily_check_of_a_feed_install_asks_once_a_day_and_not_when_switched_off()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "1.0.0" } });
        var workspace = NewWorkspace();

        await Chosen("0.9.0", workspace).StatusAsync(force: false, default);
        await Chosen("0.9.0", workspace).StatusAsync(force: false, default);
        Assert.Single(_feed.Requests);

        Chosen("0.9.0", workspace).Settings.SetEnabled(false);
        Chosen("0.9.0", workspace).Settings.Forget();
        await Chosen("0.9.0", workspace).StatusAsync(force: false, default);
        Assert.Single(_feed.Requests);
    }

    [Fact]
    public async Task A_finding_of_the_release_feed_is_not_shown_once_the_build_has_caught_up()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "1.0.0" } });
        var workspace = NewWorkspace();
        await Chosen("0.9.0", workspace).StatusAsync(force: true, default);

        Assert.Null(Chosen("1.0.0", workspace).Snapshot().Latest);
    }

    [Fact]
    public async Task A_clone_build_compares_commits_of_main_and_never_asks_the_package_feed()
    {
        MainIsAhead();
        var service = Chosen("1.0.0-main.1942");

        var status = await service.StatusAsync(force: true, default);

        Assert.Equal(UpdateSource.Clone, status.Source);
        Assert.False(status.Latest!.IsRelease);
        Assert.Equal(2, status.Latest.Behind);
        Assert.DoesNotContain(_feed.Requests, r => r.RequestUri!.ToString() == VersionsUrl);
    }

    [Fact]
    public async Task A_remembered_clone_moves_a_feed_install_to_commits_and_the_release_finding_is_not_offered_as_commits()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "1.0.0" } });
        var workspace = NewWorkspace();
        await Chosen("0.9.0", workspace).StatusAsync(force: true, default);

        Chosen("0.9.0", workspace).Settings.SetClone(Clone);
        var chosen = Chosen("0.9.0", workspace);

        Assert.Equal(UpdateSource.Clone, chosen.Source);
        Assert.Null(chosen.Snapshot().Latest);
    }

    [Fact]
    public async Task Update_of_a_feed_install_installs_the_release_and_a_clone_build_pulls_and_packs()
    {
        StorePackage("0.9.0");
        var feedResult = await Chosen("0.9.0").ApplyAsync(Chosen("0.9.0").ReleaseInfo("1.0.0"), null, null, default);

        Assert.Equal(UpdateState.Updated, feedResult.State);
        Assert.DoesNotContain(_runner.Calls, c => c[0] == "git");

        _runner.Calls.Clear();
        StorePackage("1.0.0-main.5");
        var cloneResult = await Chosen("1.0.0-main.5").ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Updated, cloneResult.State);
        Assert.Contains(_runner.Calls, c => c is ["git", "pull", ..]);
        Assert.Contains(_runner.Calls, c => c is ["dotnet", "pack", ..]);
    }

    [Fact]
    public async Task The_feed_update_runs_dotnet_tool_update_and_touches_no_clone()
    {
        StorePackage("0.9.0");

        var result = await Service(source: UpdateSource.Feed, commit: null).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
        Assert.Equal([["dotnet", "tool", "update", "--global", "Autopilot", "--source", "https://api.nuget.org/v3/index.json"]], _runner.Calls);
        Assert.Equal(UpdateService.FeedCommand, string.Join(' ', _runner.Calls.Single()));
        Assert.DoesNotContain("--add-source", UpdateService.FeedCommand, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_feed_update_puts_the_previous_version_back()
    {
        StorePackage("0.9.0");
        var installs = 0;
        _runner.Answer = call => call switch
        {
            ["dotnet", "tool", "update", ..] when ++installs == 1 => new RunOutcome(1, "boom"),
            ["dotnet", "tool", "list", ..] => new RunOutcome(0, "Package Id   Version   Commands\nautopilot    0.8.0     autopilot\n"),
            _ => new RunOutcome(0, "ok"),
        };

        var result = await Service(source: UpdateSource.Feed).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.RolledBack, result.State);
        Assert.Contains(_runner.Calls, c => c.Contains("--version") && c.Contains("0.9.0") && c.Contains("--allow-downgrade"));
    }

    // ---------- other Autopilot programs hold the install (issue 666) ----------

    private static InstallProcess Doctor(int pid = 4242) => new(pid, "autopilot doctor --project demo", new DateTimeOffset(2026, 11, 30, 9, 30, 0, TimeSpan.Zero));

    [Fact]
    public async Task The_update_names_other_running_autopilot_programs_waits_for_them_and_then_installs()
    {
        StorePackage("0.9.0");
        _lister.Looks.Add([Doctor()]);
        _lister.Looks.Add([Doctor()]);
        _lister.Looks.Add([]);
        var lines = new List<string>();

        var result = await Service(source: UpdateSource.Feed).ApplyAsync(Info(), lines.Add, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
        Assert.Contains(lines, l => l.Contains("process 4242", StringComparison.Ordinal) && l.Contains("autopilot doctor --project demo", StringComparison.Ordinal) && l.Contains("2026-11-30 09:30:00", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("Waiting up to", StringComparison.Ordinal) && l.Contains("not stopped", StringComparison.Ordinal));
        Assert.Contains(_runner.Calls, c => c is ["dotnet", "tool", "update", ..]);
    }

    [Fact]
    public async Task The_update_gives_up_after_the_wait_with_the_list_and_installs_nothing()
    {
        StorePackage("0.9.0");
        _lister.Looks.Add([Doctor()]);
        var workspace = NewWorkspace();

        var result = await Service(workspace, source: UpdateSource.Feed).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.Contains("process 4242", result.Message, StringComparison.Ordinal);
        Assert.Contains("autopilot doctor --project demo", result.Message, StringComparison.Ordinal);
        Assert.Contains("does not stop them", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_runner.Calls, c => c is ["dotnet", "tool", "update", ..]);
        Assert.Contains("RESULT refused", File.ReadAllText(Path.Combine(UpdatesFolder(workspace), "update.log")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_clone_update_also_waits_for_other_programs_before_installing()
    {
        var workspace = NewWorkspace();
        _lister.Looks.Add([Doctor()]);

        var result = await Service(workspace).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.DoesNotContain(_runner.Calls, c => c is ["dotnet", "tool", "update", ..]);
    }

    [Fact]
    public async Task The_update_does_not_wait_for_itself_or_for_the_ui_it_stops()
    {
        StorePackage("0.9.0");
        _lister.Looks.Add([Doctor(777), Doctor(555)]);

        var result = await Service(source: UpdateSource.Feed).ApplyAsync(Info(), null, new UpdateRestart("autopilot", ["ui"], StopPid: 555), default);

        Assert.Equal(UpdateState.Updated, result.State);
        Assert.Equal(1, _lister.Calls);
    }

    [Fact]
    public void A_command_line_runs_from_the_install_when_it_names_the_tool_store_or_the_shim()
    {
        var tools = Path.Combine(_temp, "dotnet-tools");
        var store = tools.Replace('\\', '/') + "/.store/autopilot/1.0.0/autopilot/1.0.0/tools/net10.0/any/Autopilot.Cli.dll";

        Assert.True(SystemInstallProcessLister.RunsFromInstall("dotnet " + store + " doctor", tools));
        Assert.True(SystemInstallProcessLister.RunsFromInstall("\"" + Path.Combine(tools, "autopilot.exe") + "\" doctor", tools));
        Assert.False(SystemInstallProcessLister.RunsFromInstall(Path.Combine(tools, "autopilotx.exe"), tools));
        Assert.False(SystemInstallProcessLister.RunsFromInstall("dotnet other.dll", tools));
    }

    [Fact]
    public void Lines_of_the_process_table_are_read_with_id_start_and_command_line()
    {
        var found = SystemInstallProcessLister.Parse("12|2026-11-30T09:30:00.0000000Z|autopilot doctor\n13||a | b\nbad line\n");

        Assert.Equal([12, 13], found.Select(p => p.Pid));
        Assert.Equal("autopilot doctor", found[0].CommandLine);
        Assert.NotNull(found[0].Started);
        Assert.Null(found[1].Started);
        Assert.Equal("a | b", found[1].CommandLine);
    }

    [Fact]
    public async Task A_program_that_starts_during_the_install_is_named_and_waited_for_and_the_install_is_tried_again()
    {
        StorePackage("0.9.0");
        _lister.Looks.AddRange([[], [Doctor(9001)], [Doctor(9001)], []]);
        var installs = 0;
        _runner.Answer = call => call is ["dotnet", "tool", "update", ..] && ++installs == 1 ? new RunOutcome(1, "Access to the path is denied") : new RunOutcome(0, "ok");
        var lines = new List<string>();

        var result = await Service(source: UpdateSource.Feed).ApplyAsync(Info(), lines.Add, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
        Assert.Equal(2, installs);
        Assert.Contains(lines, l => l.Contains("process 9001", StringComparison.Ordinal));
        Assert.Contains("Trying the install again.", lines);
    }

    [Fact]
    public async Task A_failed_install_with_no_other_program_goes_straight_to_the_rollback()
    {
        StorePackage("0.9.0");
        var installs = 0;
        _runner.Answer = call => call switch
        {
            ["dotnet", "tool", "update", ..] when ++installs == 1 => new RunOutcome(1, "boom"),
            ["dotnet", "tool", "list", ..] => new RunOutcome(0, "autopilot    0.9.0     autopilot\n"),
            _ => new RunOutcome(0, "ok"),
        };

        var result = await Service(source: UpdateSource.Feed).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.RolledBack, result.State);
        Assert.Equal(1, installs);
    }

    [Fact]
    public void The_windows_script_tries_the_install_again_before_it_goes_back()
    {
        var script = UpdateService.Script("1.0.0", null, null, null, 1, "update.log");

        Assert.Contains(":install", script, StringComparison.Ordinal);
        Assert.Contains("if %fails% GEQ 3 goto failed", script, StringComparison.Ordinal);
        Assert.Contains("timeout /t 20", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_feed_update_of_a_copy_that_is_not_a_global_tool_prints_the_command()
    {
        var result = await Service(source: UpdateSource.Feed, globalTool: false).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Manual, result.State);
        Assert.Equal(UpdateService.FeedCommand, result.Command);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task The_feed_update_on_Windows_hands_the_install_to_the_script()
    {
        var workspace = NewWorkspace();
        StorePackage("0.9.0");

        var result = await Service(workspace, inPlace: false, source: UpdateSource.Feed).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Scheduled, result.State);
        var script = File.ReadAllText(Path.Combine(UpdatesFolder(workspace), "update.cmd"));
        Assert.Contains(UpdateService.FeedCommand, script, StringComparison.Ordinal);
        Assert.Contains("dotnet tool update --global Autopilot --source https://api.nuget.org/v3/index.json", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--add-source", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--version 0.9.0-main", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_newest_release_is_the_highest_stable_version_on_the_feed()
    {
        _feed.Routes[VersionsUrl] = () => Json(new { versions = new[] { "0.9.0", "1.0.0-rc.1", "1.2.0", "1.10.0", "1.9.0" } });

        Assert.Equal("1.10.0", await Service(source: UpdateSource.Feed).LatestReleaseAsync(default));
    }

    [Fact]
    public async Task No_release_or_no_network_is_null()
    {
        Assert.Null(await Service(source: UpdateSource.Feed).LatestReleaseAsync(default));
        _feed.Failure = new HttpRequestException("offline");
        Assert.Null(await Service(source: UpdateSource.Feed).LatestReleaseAsync(default));
    }

    [Theory]
    [InlineData("1.0.0", "0.9.0", null, true)]
    [InlineData("1.0.0", "1.0.0", null, false)]
    [InlineData("1.0.0", "1.0.0-main.55", null, true)]
    [InlineData("1.0.0", "1.1.0-main.55", null, false)]
    [InlineData("1.0.0", "2.0.0", "abc1234", false)]
    public void A_release_is_newer_when_its_number_is_higher_or_the_build_is_a_pre_release_of_it(string release, string installed, string? commit, bool newer) =>
        Assert.Equal(newer, PackageFeed.IsNewer(release, new AppVersion(installed, commit)));

    // ---------- the update ----------

    [Fact]
    public async Task The_update_takes_the_version_from_Directory_Build_props_of_the_pulled_clone()
    {
        File.WriteAllText(
            Path.Combine(Clone, "Directory.Build.props"),
            "<Project><PropertyGroup><Version Condition=\"'$(Version)' == ''\">1.0.0</Version></PropertyGroup></Project>");
        var workspace = NewWorkspace();
        StorePackage("0.9.0");

        var result = await Service(workspace).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
        Assert.Contains(_runner.Calls, c => c[0] == "dotnet" && c[1] == "pack" && c.Contains("-p:Version=1.0.0-main.1234"));
        Assert.Contains("Autopilot 1.0.0-main.1234 is installed", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("v1.1.20\nv1.1.19\n", "0", "1.1.20")]
    [InlineData("v1.1.20\nv1.1.9\nv1.2.0-rc.1\nlatest\n", "3", "1.1.21-main.3")]
    [InlineData("v1.2.0-rc.1\nlatest\n", "1234", "0.9.0-main.1234")]
    [InlineData("", "1234", "0.9.0-main.1234")]
    public async Task A_clone_build_takes_its_version_from_the_highest_stable_tag_before_it(string tags, string sinceTag, string expected)
    {
        StorePackage("0.9.0");
        _runner.Answer = c => c switch
        {
            ["git", "tag", ..] => new RunOutcome(0, tags),
            ["git", "rev-list", "--count", var range] => new RunOutcome(0, (range == "HEAD" ? "1234" : sinceTag) + "\n"),
            _ => Healthy(c),
        };

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
        Assert.Contains(_runner.Calls, c => c[0] == "dotnet" && c[1] == "pack" && c.Contains($"-p:Version={expected}"));
    }

    [Fact]
    public async Task A_failing_tag_command_falls_back_to_the_total_commit_count()
    {
        StorePackage("0.9.0");
        _runner.Answer = c => c is ["git", "tag", ..] ? new RunOutcome(1, "fatal") : Healthy(c);

        await Service().ApplyAsync(Info(), null, null, default);

        Assert.Contains(_runner.Calls, c => c[0] == "dotnet" && c[1] == "pack" && c.Contains("-p:Version=0.9.0-main.1234"));
    }

    [Theory]
    [InlineData("1.1.21", "1.1.21-main.3", true)]
    [InlineData("1.1.20", "1.1.21-main.3", false)]
    [InlineData("1.1.20", "1.1.20", false)]
    public void A_release_is_compared_with_a_clone_build_by_its_tag_based_version(string release, string installed, bool newer) =>
        Assert.Equal(newer, PackageFeed.IsNewer(release, new AppVersion(installed, null)));

    [Fact]
    public async Task The_update_pulls_packs_and_installs_what_a_person_does_by_hand()
    {
        var workspace = NewWorkspace();
        StorePackage("0.9.0");
        var lines = new List<string>();

        var result = await Service(workspace).ApplyAsync(Info(), lines.Add, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
        var folder = Path.Combine(UpdatesFolder(workspace), "0.9.0-main.1234");
        Assert.Equal(
            [
                ["git", "status", "--porcelain", "--untracked-files=no"],
                ["git", "rev-parse", "--abbrev-ref", "HEAD"],
                ["git", "fetch", "origin", "main"],
                ["git", "ls-files", "--others", "--exclude-standard"],
                ["git", "pull", "--ff-only", "origin", "main"],
                ["git", "tag", "--merged", "HEAD", "--list", "v*"],
                ["git", "rev-list", "--count", "HEAD"],
                ["dotnet", "pack", Path.Combine("src", "Autopilot.Cli"), "-c", "Release", "-o", folder, "-p:Version=0.9.0-main.1234"],
                ["dotnet", "tool", "update", "--global", "Autopilot", "--version", "0.9.0-main.1234", "--source", folder, "--allow-downgrade"],
            ],
            _runner.Calls);
        var progress = Service(workspace).ReadProgress();
        Assert.StartsWith("updated ", progress.Result, StringComparison.Ordinal);
        Assert.Contains("Kept the package of 0.9.0 to go back to.", progress.Lines);
        Assert.Equal(lines.Count - 1, progress.Lines.Count);
    }

    [Fact]
    public async Task A_clone_with_local_changes_is_refused_and_nothing_is_pulled()
    {
        _runner.Answer = c => c is ["git", "status", ..] ? new RunOutcome(0, " M src/File.cs\n") : Healthy(c);

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.Contains("local changes", result.Message, StringComparison.Ordinal);
        Assert.Contains("git pull --ff-only origin main", result.Command, StringComparison.Ordinal);
        Assert.False(_runner.Ran("git", "pull"));
        Assert.False(_runner.Ran("dotnet", "pack"));
    }

    [Fact]
    public async Task A_clone_on_another_branch_gets_the_commands()
    {
        _runner.Answer = c => c is ["git", "rev-parse", ..] ? new RunOutcome(0, "feature/x\n") : Healthy(c);

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Manual, result.State);
        Assert.Contains("feature/x", result.Message, StringComparison.Ordinal);
        Assert.False(_runner.Ran("git", "pull"));
    }

    [Fact]
    public async Task Without_a_known_clone_the_commands_are_shown()
    {
        var result = await Service(clone: Path.Combine(_temp, "gone")).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Manual, result.State);
        Assert.Contains("git pull --ff-only origin main", result.Command, StringComparison.Ordinal);
        Assert.Contains("dotnet pack src/Autopilot.Cli -c Release -o artifacts", result.Command, StringComparison.Ordinal);
        Assert.Contains("dotnet tool update --global Autopilot --source artifacts", result.Command, StringComparison.Ordinal);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task A_folder_that_is_not_a_git_checkout_gets_the_commands()
    {
        var plain = Path.Combine(_temp, "plain");
        Directory.CreateDirectory(plain);

        var result = await Service(clone: plain).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Manual, result.State);
        Assert.Contains("not a git checkout", result.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task A_chosen_clone_wins_over_the_one_the_build_came_from()
    {
        var workspace = NewWorkspace();
        var other = Path.Combine(_temp, "other");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        var service = Service(workspace);
        service.Settings.SetClone(other);

        Assert.Equal((other, "chosen"), service.ResolveClone());
        service.Settings.SetClone(null);
        Assert.Equal((Clone, "built"), service.ResolveClone());
    }

    [Fact]
    public async Task A_copy_that_is_not_a_global_tool_gets_the_commands_instead_of_a_failure()
    {
        var result = await Service(globalTool: false).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Manual, result.State);
        Assert.Contains("dotnet tool update --global Autopilot --source artifacts", result.Command, StringComparison.Ordinal);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task A_failed_pull_stops_before_anything_is_built_or_installed()
    {
        _runner.Answer = c => c is ["git", "pull", ..] ? new RunOutcome(1, "fatal: not possible to fast-forward") : Healthy(c);

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Failed, result.State);
        Assert.False(_runner.Ran("dotnet", "pack"));
        Assert.False(_runner.Ran("dotnet", "tool"));
    }

    [Fact]
    public async Task A_failed_pack_leaves_the_installed_tool_alone()
    {
        _runner.Answer = c => c is ["dotnet", "pack", ..] ? new RunOutcome(1, "error CS1002") : Healthy(c);

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Failed, result.State);
        Assert.Contains("unchanged", result.Message, StringComparison.Ordinal);
        Assert.False(_runner.Ran("dotnet", "tool"));
    }

    [Fact]
    public async Task A_build_without_a_commit_is_not_updated()
    {
        var result = await Service(commit: null).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task The_update_is_refused_while_the_pool_runs()
    {
        var workspace = NewWorkspace();
        RegisterProject(workspace);
        _alive.Add(4321);
        new PoolStateStore(workspace, "shop").Beat(4321, DateTimeOffset.UtcNow);

        var result = await Service(workspace, now: DateTimeOffset.UtcNow).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.Contains("shop", result.Message, StringComparison.Ordinal);
        Assert.Contains("pool is running", result.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task A_pool_whose_process_is_gone_does_not_block()
    {
        var workspace = NewWorkspace();
        RegisterProject(workspace);
        new PoolStateStore(workspace, "shop").Beat(4321, DateTimeOffset.UtcNow);

        var result = await Service(workspace, now: DateTimeOffset.UtcNow).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Updated, result.State);
    }

    [Fact]
    public async Task The_update_is_refused_while_a_job_runs()
    {
        var workspace = NewWorkspace();
        RegisterProject(workspace);
        var jobs = new JobService(workspace, "shop", _alive.Contains);
        var job = jobs.Create("7");
        _alive.Add(555);
        jobs.MarkRunning(job.Id, 555);

        var result = await Service(workspace).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.Contains("job is running", result.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task The_update_is_refused_while_a_run_holds_the_project_lock()
    {
        var workspace = NewWorkspace();
        RegisterProject(workspace);
        _alive.Add(901);
        new ProjectRunLock(workspace, _alive.Contains, () => 901).Acquire("shop", "implement 7");

        var result = await Service(workspace).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Refused, result.State);
        Assert.Contains("a run is active", result.Message, StringComparison.Ordinal);
    }

    // ---------- rollback ----------

    [Fact]
    public async Task A_failed_install_that_left_the_old_version_in_place_is_reported_as_rolled_back()
    {
        StorePackage("0.9.0");
        _runner.Answer = c => c is ["dotnet", "tool", "update", ..] ? new RunOutcome(1, "error: could not install") : Healthy(c);

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.RolledBack, result.State);
        Assert.Contains("0.9.0 is still installed", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_install_that_broke_the_tool_puts_the_kept_package_back()
    {
        var workspace = NewWorkspace();
        StorePackage("0.9.0");
        _runner.Answer = c => c switch
        {
            ["dotnet", "tool", "list", ..] => new RunOutcome(0, "Package Id   Version   Commands\n"),
            ["dotnet", "tool", "update", _, _, "--version", "0.9.0-main.1234", ..] => new RunOutcome(1, "error"),
            _ => Healthy(c),
        };

        var result = await Service(workspace).ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.RolledBack, result.State);
        var previous = Path.Combine(UpdatesFolder(workspace), "previous");
        Assert.Equal(["dotnet", "tool", "update", "--global", "Autopilot", "--version", "0.9.0", "--source", previous, "--allow-downgrade"], _runner.Calls.Last());
        Assert.True(File.Exists(Path.Combine(previous, "Autopilot.0.9.0.nupkg")));
        Assert.StartsWith("rollback ", Service(workspace).ReadProgress().Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_the_old_version_cannot_be_put_back_the_message_gives_the_command()
    {
        StorePackage("0.9.0");
        _runner.Answer = c => c switch
        {
            ["dotnet", "tool", "list", ..] => new RunOutcome(0, string.Empty),
            ["dotnet", "tool", "update", ..] => new RunOutcome(1, "error"),
            _ => Healthy(c),
        };

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Failed, result.State);
        Assert.Contains("dotnet tool update --global Autopilot --version 0.9.0", result.Message, StringComparison.Ordinal);
        Assert.Contains("--allow-downgrade", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_kept_package_a_broken_install_is_reported_with_the_command_to_repair_it()
    {
        _runner.Answer = c => c switch
        {
            ["dotnet", "tool", "list", ..] => new RunOutcome(0, string.Empty),
            ["dotnet", "tool", "update", ..] => new RunOutcome(1, "error"),
            _ => Healthy(c),
        };

        var result = await Service().ApplyAsync(Info(), null, null, default);

        Assert.Equal(UpdateState.Failed, result.State);
        Assert.Contains("--version 0.9.0-main.1234", result.Message, StringComparison.Ordinal);
    }

    // ---------- Windows: finish after exit ----------

    [Fact]
    public async Task Where_files_are_locked_the_install_is_handed_to_a_script_that_waits_for_the_program_to_exit()
    {
        var workspace = NewWorkspace();
        StorePackage("0.9.0");

        var result = await Service(workspace, inPlace: false).ApplyAsync(Info(), null, new UpdateRestart("C:\\tools\\autopilot.exe", ["ui", "--no-open"], 31), default);

        Assert.Equal(UpdateState.Scheduled, result.State);
        Assert.False(_runner.Ran("dotnet", "tool"));
        Assert.True(_runner.Ran("dotnet", "pack"));
        var launched = Assert.Single(_launcher.Launched);
        Assert.Equal("cmd.exe", launched.File);
        var script = File.ReadAllText(launched.Arguments[1]);
        Assert.Contains("tasklist /FI \"PID eq 777\"", script, StringComparison.Ordinal);
        Assert.Contains("taskkill /PID 31 /T /F", script, StringComparison.Ordinal);
        Assert.Contains("dotnet tool update --global Autopilot --version 0.9.0-main.1234 --source", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--add-source", script, StringComparison.Ordinal);
        Assert.Contains("dotnet tool update --global Autopilot --version 0.9.0 --source", script, StringComparison.Ordinal);
        Assert.Equal(2, script.Split('\n').Count(l => l.StartsWith("dotnet tool update", StringComparison.Ordinal) && l.Contains("--allow-downgrade", StringComparison.Ordinal)));
        Assert.Contains("start \"\" C:\\tools\\autopilot.exe ui --no-open", script, StringComparison.Ordinal);
        Assert.Contains("RESULT updated", script, StringComparison.Ordinal);
        Assert.Contains("RESULT rollback", script, StringComparison.Ordinal);
        Assert.Contains("\r\n", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_log_of_a_script_that_is_still_running_has_no_result_yet()
    {
        var service = Service();
        Directory.CreateDirectory(Path.GetDirectoryName(service.LogPath)!);
        File.WriteAllLines(service.LogPath, ["> git pull", "Running: dotnet tool update"]);

        var progress = service.ReadProgress();

        Assert.Null(progress.Result);
        Assert.Equal(2, progress.Lines.Count);
    }

    // ---------- small pieces ----------

    [Fact]
    public void The_version_is_read_with_its_short_commit()
    {
        Assert.Equal(new AppVersion("0.9.3", "7cf4dde"), AppVersion.Parse("0.9.3+7cf4dde80db6fd147577bcc22d9dbc5056e7f339"));
        Assert.Equal(new AppVersion("0.9.3", null), AppVersion.Parse("0.9.3"));
        Assert.Equal(new AppVersion("0.9.3", null), AppVersion.Parse("0.9.3+build.5"));
        Assert.Equal("0.9.3 (7cf4dde)", AppVersion.Parse("0.9.3+7cf4dde80db6").Display);
        Assert.Equal("0.9.0", AppVersion.Parse("0.9.0-main.1234+abc1234").BaseNumber);
        Assert.Equal("0.0.0", AppVersion.Parse(null).Number);
        Assert.Matches(@"^\d+\.\d+\.\d+", AppVersion.Current().Number);
    }

    [Fact]
    public void The_installed_version_is_read_from_the_tool_list()
    {
        Assert.Equal("0.9.0", UpdateService.InstalledVersion("Package Id   Version   Commands\n-----\nautopilot    0.9.0     autopilot\nother   1.0.0   other\n"));
        Assert.Null(UpdateService.InstalledVersion("Package Id   Version   Commands\n"));
    }

    [Fact]
    public void A_program_inside_the_tools_folder_is_a_global_tool()
    {
        Assert.Equal(InstallKind.GlobalTool, Service().Install());
        Assert.Equal(InstallKind.Other, Service(globalTool: false).Install());
    }

    [Fact]
    public void The_build_knows_the_clone_it_came_from()
    {
        var built = new UpdateService(NewWorkspace(), new UpdateOptions()).ResolveClone();

        Assert.Equal("built", built.Source);
        Assert.True(File.Exists(Path.Combine(built.Path!, "Autopilot.slnx")), built.Path);
    }

    [Fact]
    public void The_progress_is_read_while_the_update_is_writing_its_log()
    {
        var service = Service();
        Directory.CreateDirectory(service.UpdatesFolder);
        File.WriteAllText(service.LogPath, "> git status" + Environment.NewLine);

        // Open the way File.AppendAllText opens it while the update adds a line.
        using var writer = new FileStream(service.LogPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        var progress = service.ReadProgress();

        // A reader that opens the log while it is written must also let the next line be written: if it did not,
        // the update would fail with "the file is being used by another process".
        Assert.Equal(["> git status"], progress.Lines);
    }
}
