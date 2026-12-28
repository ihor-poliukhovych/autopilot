using System.Net;
using System.Text.Json;
using Autopilot.Core.Pool;
using Autopilot.Core.Updates;
using Autopilot.TestSupport;

namespace Autopilot.Web.Tests;

/// <summary>The Update button's endpoints against a fake commits feed and a fake git and dotnet.</summary>
public sealed class UpdateApiTests : IDisposable
{
    private const string HeadUrl = "https://feed.test/commits/main";
    private const string Head = "9f8e7d6c5b4a39281706f5e4d3c2b1a098765432";

    private readonly string _clone = Path.Combine(Path.GetTempPath(), "autopilot-clone-" + Guid.NewGuid().ToString("N")[..8]);

    public UpdateApiTests() => Directory.CreateDirectory(Path.Combine(_clone, ".git"));

    public void Dispose()
    {
        if (Directory.Exists(_clone))
        {
            Directory.Delete(_clone, recursive: true);
        }
    }

    private sealed class Feed : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            var json = url == HeadUrl
                ? "{\"sha\":\"" + Head + "\",\"commit\":{\"message\":\"fix: third\"}}"
                : "{\"status\":\"ahead\",\"ahead_by\":2,\"commits\":[{\"sha\":\"1111111aaaa\",\"commit\":{\"message\":\"feat: first\"}},{\"sha\":\"" + Head + "\",\"commit\":{\"message\":\"fix: third\"}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class Runner : IUpdateRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
        {
            string[] call = [file, .. arguments];
            Calls.Add(call);
            return Task.FromResult(call switch
            {
                ["git", "status", ..] => new RunOutcome(0, string.Empty),
                ["git", "ls-files", ..] => new RunOutcome(0, string.Empty),
                ["git", "rev-parse", ..] => new RunOutcome(0, "main\n"),
                ["git", "rev-list", ..] => new RunOutcome(0, "55\n"),
                _ => new RunOutcome(0, "ok"),
            });
        }
    }

    private UpdateOptions Options(Feed feed, Runner runner, HashSet<int>? alive = null, string? commit = "abc1234") => new()
    {
        Source = UpdateSource.Clone,
        Current = new AppVersion("0.9.0", commit),
        Feed = new CommitFeedOptions { HeadUrl = HeadUrl, CompareUrl = "https://feed.test/compare/{base}...{head}", CompareWebUrl = "https://feed.test/web/{base}...{head}" },
        Http = new HttpClient(feed),
        Runner = runner,
        IsProcessAlive = pid => alive?.Contains(pid) ?? false,
        ToolsFolder = Path.Combine(_clone, "tools"),
        ProcessPath = Path.Combine(_clone, "tools", "autopilot"),
        BuiltFrom = _clone,
        RunsInPlace = true,
    };

    private const string VersionsUrl = "https://feed.test/nuget/autopilot/index.json";

    /// <summary>The package feed: the versions list, and nothing else (a request to GitHub fails the test).</summary>
    private sealed class PackageHandler(string versions) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            return Task.FromResult(url == VersionsUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(versions) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>A copy installed from the package feed: the default source, no clone anywhere.</summary>
    private UpdateOptions FeedOptions(PackageHandler handler, Runner runner, string number = "0.9.0") => new()
    {
        Current = new AppVersion(number, "abc1234"),
        Packages = new PackageFeedOptions { VersionsUrl = VersionsUrl },
        Feed = new CommitFeedOptions { HeadUrl = HeadUrl, CompareUrl = "https://feed.test/compare/{base}...{head}", CompareWebUrl = "https://feed.test/web/{base}...{head}" },
        Http = new HttpClient(handler),
        Runner = runner,
        IsProcessAlive = _ => false,
        ToolsFolder = Path.Combine(_clone, "tools"),
        ProcessPath = Path.Combine(_clone, "tools", "autopilot"),
        BuiltFrom = _clone,
        RunsInPlace = true,
    };

    private static async Task<JsonElement> FinishedUpdateAsync(UiFixture ui)
    {
        JsonElement progress = default;
        await Wait.UntilAsync(
            async () =>
            {
                (_, progress) = await ui.GetAsync("/api/update/progress");
                return !progress.GetProperty("running").GetBoolean() && progress.GetProperty("result").ValueKind == JsonValueKind.String;
            },
            "the update to end");
        return progress;
    }

    [Fact]
    public async Task The_page_reads_the_version_and_how_far_it_is_behind_main()
    {
        var feed = new Feed();
        await using var ui = new UiFixture(updates: Options(feed, new Runner()));

        var (status, body) = await ui.GetAsync("/api/update");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("0.9.0 (abc1234)", body.GetProperty("current").GetProperty("display").GetString());
        var latest = body.GetProperty("latest");
        Assert.Equal(2, latest.GetProperty("behind").GetInt32());
        Assert.Equal("9f8e7d6", latest.GetProperty("head").GetString());
        Assert.Equal(["fix: third", "feat: first"], latest.GetProperty("commits").EnumerateArray().Select(c => c.GetProperty("subject").GetString()));
        Assert.Equal(_clone, body.GetProperty("clone").GetString());
        Assert.Equal("built", body.GetProperty("cloneSource").GetString());
        Assert.True(body.GetProperty("checkEnabled").GetBoolean());
    }

    [Fact]
    public async Task Opening_more_pages_does_not_ask_again_the_same_day()
    {
        var feed = new Feed();
        await using var ui = new UiFixture(updates: Options(feed, new Runner()));

        await ui.GetAsync("/api/update");
        var asked = feed.Requests.Count;
        await ui.GetAsync("/api/update");
        await ui.GetAsync("/api/update");

        Assert.Equal(asked, feed.Requests.Count);
    }

    [Fact]
    public async Task Turning_the_check_off_sends_nothing_and_the_button_still_works()
    {
        var feed = new Feed();
        await using var ui = new UiFixture(updates: Options(feed, new Runner()));

        var (saved, off) = await ui.SendAsync(HttpMethod.Put, "/api/update/settings", new { checkEnabled = false });
        var (_, quiet) = await ui.GetAsync("/api/update");

        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.False(off.GetProperty("checkEnabled").GetBoolean());
        Assert.False(quiet.GetProperty("checkEnabled").GetBoolean());
        Assert.Empty(feed.Requests);

        var (_, pressed) = await ui.PostAsync("/api/update/check");
        Assert.NotEmpty(feed.Requests);
        Assert.Equal(2, pressed.GetProperty("latest").GetProperty("behind").GetInt32());
    }

    [Fact]
    public async Task The_clone_can_be_chosen_and_forgotten()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner()));
        var other = Path.Combine(_clone, "other");

        var (_, chosen) = await ui.SendAsync(HttpMethod.Put, "/api/update/settings", new { setClone = true, clonePath = other });
        Assert.Equal(other, chosen.GetProperty("clone").GetString());
        Assert.Equal("chosen", chosen.GetProperty("cloneSource").GetString());

        var (_, forgotten) = await ui.SendAsync(HttpMethod.Put, "/api/update/settings", new { setClone = true, clonePath = "" });
        Assert.Equal("built", forgotten.GetProperty("cloneSource").GetString());
    }

    [Fact]
    public async Task Update_without_anything_newer_is_refused()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner(), commit: null));

        var (status, body) = await ui.PostAsync("/api/update/start");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("nothing newer", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_is_refused_while_the_pool_runs_and_names_the_project()
    {
        var runner = new Runner();
        var alive = new HashSet<int> { 4321 };
        await using var ui = new UiFixture(updates: Options(new Feed(), runner, alive));
        await ui.CreateProjectAsync("shop");
        await ui.GetAsync("/api/update");
        new PoolStateStore(ui.Workspace, "shop").Beat(4321, DateTimeOffset.UtcNow);

        var (status, body) = await ui.PostAsync("/api/update/start");
        var (_, view) = await ui.GetAsync("/api/update");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("shop", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Contains("pool is running", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
        Assert.Equal("shop", view.GetProperty("busy")[0].GetProperty("key").GetString());
    }

    [Fact]
    public async Task Update_starts_while_the_pool_runs_when_the_person_chose_to_continue()
    {
        var runner = new Runner();
        var alive = new HashSet<int> { 4321 };
        await using var ui = new UiFixture(updates: Options(new Feed(), runner, alive));
        await ui.CreateProjectAsync("shop");
        await ui.GetAsync("/api/update");
        new PoolStateStore(ui.Workspace, "shop").Beat(4321, DateTimeOffset.UtcNow);

        var (status, _) = await ui.PostAsync("/api/update/start", new { force = true });

        Assert.Equal(HttpStatusCode.Accepted, status);
        var progress = await FinishedUpdateAsync(ui);

        Assert.Equal("updated", progress.GetProperty("result").GetString());
        Assert.Contains(progress.GetProperty("lines").EnumerateArray(), l => l.GetString()!.StartsWith("Continuing although work runs", StringComparison.Ordinal));
    }

    /// <summary>A pool run of project shop with two agents; the test ends it by taking its pid out of <paramref name="alive"/>.</summary>
    private static PoolStateStore StartFakePool(UiFixture ui, HashSet<int> alive)
    {
        var state = new PoolStateStore(ui.Workspace, "shop");
        state.Beat(4321, DateTimeOffset.UtcNow);
        state.SetSlot("7", "running", null, DateTimeOffset.UtcNow, PoolStages.Build);
        state.SetSlot("8", "running", null, DateTimeOffset.UtcNow, PoolStages.Build);
        PoolRunCommandStore.Save(ui.Workspace, "shop", new PoolRunCommand(4321, "autopilot", ["pool", "run", "--project", "shop"], ui.RepoFolder));
        alive.Add(4321);
        return state;
    }

    private static void EndFakePool(PoolStateStore state, HashSet<int> alive)
    {
        state.ClearSlots();
        state.EndBeat(4321);
        alive.Remove(4321);
    }

    [Fact]
    public async Task The_popover_data_says_what_runs_and_whether_the_pool_can_start_again()
    {
        var alive = new HashSet<int>();
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner(), alive));
        await ui.CreateProjectAsync("shop");
        await ui.GetAsync("/api/update");
        StartFakePool(ui, alive);

        var (_, view) = await ui.GetAsync("/api/update");

        var pool = view.GetProperty("pools")[0];
        Assert.Equal("shop", pool.GetProperty("key").GetString());
        Assert.Equal(2, pool.GetProperty("agents").GetInt32());
        Assert.Equal(2, pool.GetProperty("tasks").GetInt32());
        Assert.True(pool.GetProperty("restartable").GetBoolean());
    }

    [Fact]
    public async Task Pause_and_wait_pauses_the_pool_waits_for_the_agents_updates_and_starts_the_pool_again()
    {
        var runner = new Runner();
        var alive = new HashSet<int>();
        await using var ui = new UiFixture(updates: Options(new Feed(), runner, alive));
        await ui.CreateProjectAsync("shop");
        await ui.GetAsync("/api/update");
        var state = StartFakePool(ui, alive);

        var (status, _) = await ui.PostAsync("/api/update/start", new { mode = "wait" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        JsonElement waiting = default;
        await Wait.UntilAsync(async () =>
        {
            (_, waiting) = await ui.GetAsync("/api/update/progress");
            return waiting.GetProperty("waiting").GetProperty("agents").GetInt32() == 2;
        }, "the page to see two agents");

        // While it waits: the pool is paused, nothing is installed yet.
        Assert.NotNull(state.CurrentPause());
        Assert.Equal("wait", waiting.GetProperty("mode").GetString());
        AssertOnlyPreflightChecks(runner);

        EndFakePool(state, alive);
        var progress = await FinishedUpdateAsync(ui);

        Assert.Equal("updated", progress.GetProperty("result").GetString());
        Assert.Contains(runner.Calls, c => c is ["dotnet", "tool", "update", ..]);
        Assert.Null(state.CurrentPause());
        Assert.Contains(ui.Launcher.Launched, l => l.Arguments.Contains("pool") && l.Arguments.Contains("run"));
        Assert.Contains(progress.GetProperty("lines").EnumerateArray(), l => l.GetString()!.StartsWith("Paused the pool of project shop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_resumes_the_pool_and_updates_nothing()
    {
        var runner = new Runner();
        var alive = new HashSet<int>();
        await using var ui = new UiFixture(updates: Options(new Feed(), runner, alive));
        await ui.CreateProjectAsync("shop");
        await ui.GetAsync("/api/update");
        var state = StartFakePool(ui, alive);
        await ui.PostAsync("/api/update/start", new { mode = "wait" });
        await Wait.UntilAsync(() => Task.FromResult(state.CurrentPause() is not null), "the pool to be paused");

        var (_, cancelled) = await ui.PostAsync("/api/update/cancel");
        var progress = await FinishedUpdateAsync(ui);

        Assert.True(cancelled.GetProperty("cancelled").GetBoolean());
        Assert.True(progress.GetProperty("cancelled").GetBoolean());
        Assert.Equal("refused", progress.GetProperty("result").GetString());
        Assert.Null(state.CurrentPause());
        AssertOnlyPreflightChecks(runner);
    }

    /// <summary>Only the checks before the pause ran: git status, rev-parse, fetch (of main) and ls-files, nothing that changes the clone or installs.</summary>
    private static void AssertOnlyPreflightChecks(Runner runner)
    {
        Assert.All(runner.Calls.ToArray(), c =>
            Assert.True(
                c is ["git", "status", ..] or ["git", "rev-parse", ..] or ["git", "ls-files", ..] or ["git", "fetch", "origin", "main"],
                "unexpected command: " + string.Join(' ', c)));
    }

    [Fact]
    public async Task Update_now_asks_the_pool_to_stop_its_agents_updates_and_starts_the_pool_again()
    {
        var runner = new Runner();
        var alive = new HashSet<int>();
        await using var ui = new UiFixture(updates: Options(new Feed(), runner, alive));
        await ui.CreateProjectAsync("shop");
        await ui.GetAsync("/api/update");
        var state = StartFakePool(ui, alive);
        await ui.PostAsync("/api/update/start", new { mode = "stop" });
        await Wait.UntilAsync(() => Task.FromResult(state.CurrentPause() is { } p && PoolStateStore.StopsRunningTasks(p)), "the agents to be asked to stop");

        EndFakePool(state, alive);
        var progress = await FinishedUpdateAsync(ui);

        Assert.Equal("updated", progress.GetProperty("result").GetString());
        Assert.Empty(ui.Killer.Killed);
        Assert.Contains(ui.Launcher.Launched, l => l.Arguments.Contains("pool") && l.Arguments.Contains("run"));
        Assert.Null(state.CurrentPause());
    }

    [Fact]
    public async Task A_wrong_mode_is_refused()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner()));
        await ui.GetAsync("/api/update");

        var (status, _) = await ui.PostAsync("/api/update/start", new { mode = "later" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Update_pulls_packs_installs_and_restarts_the_ui()
    {
        var runner = new Runner();
        await using var ui = new UiFixture(updates: Options(new Feed(), runner));
        await ui.GetAsync("/api/update");

        var (status, started) = await ui.PostAsync("/api/update/start");
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("9f8e7d6", started.GetProperty("head").GetString());

        var progress = await FinishedUpdateAsync(ui);

        Assert.Equal("updated", progress.GetProperty("result").GetString());
        Assert.Contains(runner.Calls, c => c is ["git", "pull", "--ff-only", "origin", "main"]);
        Assert.Contains(runner.Calls, c => c is ["dotnet", "pack", ..]);
        Assert.Contains(runner.Calls, c => c is ["dotnet", "tool", "update", "--global", "Autopilot", "--version", "0.9.0-main.55", ..]);
        var restart = Assert.Single(ui.Launcher.Launched);
        Assert.Contains("restart", restart.Arguments);
    }

    [Fact]
    public async Task The_page_shows_the_version_and_the_pill_slot()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner()));

        var html = await ui.Client.GetStringAsync("/");
        var js = await ui.Client.GetStringAsync("/js/update.js");

        Assert.Contains("id=\"app-version\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"update-host\"", html, StringComparison.Ordinal);
        Assert.Contains("'/update/start'", js, StringComparison.Ordinal);
        Assert.Contains("Pause, update when the agents finish", js, StringComparison.Ordinal);
        Assert.Contains("Update now, stop the agents", js, StringComparison.Ordinal);
        Assert.Contains("Stop the agents and update?", js, StringComparison.Ordinal);
        Assert.DoesNotContain("Continue anyway", js, StringComparison.Ordinal);
        Assert.Contains("Check for updates", js, StringComparison.Ordinal);
        Assert.Contains("behind main", js, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_pill_sits_in_the_header_and_there_is_no_banner_row()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner()));

        var html = await ui.Client.GetStringAsync("/");
        var css = await ui.Client.GetStringAsync("/app.css");

        var headerEnd = html.IndexOf("</header>", StringComparison.Ordinal);
        var host = html.IndexOf("id=\"update-host\"", StringComparison.Ordinal);
        Assert.InRange(host, html.IndexOf("<header", StringComparison.Ordinal), headerEnd);
        // In the right group of the header, after the Feedback slot, hidden until the page finds a newer main.
        Assert.InRange(host, html.IndexOf("id=\"feedback-slot\"", StringComparison.Ordinal), headerEnd);
        Assert.Contains("id=\"update-host\" class=\"update-host\" hidden>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("update-banner", html, StringComparison.Ordinal);
        Assert.DoesNotContain(".update-banner", css, StringComparison.Ordinal);
        Assert.Contains(".update-pill", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_popover_has_the_count_the_list_the_link_Update_and_Hide_for_now()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner()));

        var js = await ui.Client.GetStringAsync("/js/update.js");

        Assert.Contains("'aria-expanded'", js, StringComparison.Ordinal);
        Assert.Contains("e.key === 'Escape'", js, StringComparison.Ordinal);
        Assert.Contains("pill.focus()", js, StringComparison.Ordinal);
        Assert.Contains("What\\'s new", js[js.IndexOf("class: 'update-pop'", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.Contains("'Hide for now'", js, StringComparison.Ordinal);
        Assert.Contains("The new commits", js, StringComparison.Ordinal);
        Assert.Contains("host.hidden = true; host.replaceChildren()", js, StringComparison.Ordinal); // no newer main: nothing shown
    }

    [Fact]
    public async Task A_feed_install_names_the_newest_release_and_never_asks_github()
    {
        var handler = new PackageHandler("{\"versions\":[\"0.9.0\",\"1.0.0\",\"1.0.1-main.7\"]}");
        await using var ui = new UiFixture(updates: FeedOptions(handler, new Runner()));

        var (status, body) = await ui.GetAsync("/api/update");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("feed", body.GetProperty("source").GetString());
        var latest = body.GetProperty("latest");
        Assert.Equal("1.0.0", latest.GetProperty("release").GetString());
        Assert.Equal("1.0.0", latest.GetProperty("head").GetString());
        Assert.Equal(0, latest.GetProperty("commits").GetArrayLength());
        Assert.EndsWith("/releases/tag/v1.0.0", latest.GetProperty("compareUrl").GetString(), StringComparison.Ordinal);
        Assert.Contains("dotnet tool update --global Autopilot", body.GetProperty("manualCommands").GetString(), StringComparison.Ordinal);
        Assert.All(handler.Requests, r => Assert.Equal(VersionsUrl, r));
    }

    [Fact]
    public async Task A_feed_install_that_has_the_newest_release_shows_no_banner()
    {
        await using var ui = new UiFixture(updates: FeedOptions(new PackageHandler("{\"versions\":[\"0.9.0\"]}"), new Runner()));

        var (_, body) = await ui.GetAsync("/api/update");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("latest").ValueKind);
    }

    [Fact]
    public async Task The_update_button_of_a_feed_install_runs_dotnet_tool_update_and_touches_no_clone()
    {
        var runner = new Runner();
        await using var ui = new UiFixture(updates: FeedOptions(new PackageHandler("{\"versions\":[\"1.0.0\"]}"), runner));
        await ui.GetAsync("/api/update");

        var (status, started) = await ui.PostAsync("/api/update/start");
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("1.0.0", started.GetProperty("head").GetString());

        var progress = await FinishedUpdateAsync(ui);

        Assert.Equal("updated", progress.GetProperty("result").GetString());
        Assert.Contains(runner.Calls, c => c is ["dotnet", "tool", "update", "--global", "Autopilot", "--add-source", ..]);
        Assert.DoesNotContain(runner.Calls, c => c[0] == "git" || c is ["dotnet", "pack", ..]);
    }

    [Fact]
    public async Task A_feed_install_with_no_newer_release_refuses_the_update_in_words_about_releases()
    {
        await using var ui = new UiFixture(updates: FeedOptions(new PackageHandler("{\"versions\":[\"0.9.0\"]}"), new Runner()));

        var (status, body) = await ui.PostAsync("/api/update/start");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("no newer release", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_clone_build_compares_commits_of_main_even_with_the_default_source()
    {
        var feed = new Feed();
        var options = FeedOptions(new PackageHandler("{\"versions\":[\"1.0.0\"]}"), new Runner(), "0.9.0-main.40");
        await using var ui = new UiFixture(updates: new UpdateOptions
        {
            Current = options.Current, Packages = options.Packages, Feed = options.Feed, Http = new HttpClient(feed), Runner = options.Runner,
            IsProcessAlive = options.IsProcessAlive, ToolsFolder = options.ToolsFolder, ProcessPath = options.ProcessPath, BuiltFrom = _clone, RunsInPlace = true,
        });

        var (_, body) = await ui.GetAsync("/api/update");

        Assert.Equal("clone", body.GetProperty("source").GetString());
        Assert.Equal(2, body.GetProperty("latest").GetProperty("behind").GetInt32());
        Assert.DoesNotContain(VersionsUrl, feed.Requests);
    }

    [Fact]
    public async Task Choosing_a_clone_in_Settings_moves_a_feed_install_to_the_clone()
    {
        await using var ui = new UiFixture(updates: FeedOptions(new PackageHandler("{\"versions\":[\"1.0.0\"]}"), new Runner()));
        var other = Path.Combine(_clone, "other");

        var (_, before) = await ui.GetAsync("/api/update");
        var (_, chosen) = await ui.SendAsync(HttpMethod.Put, "/api/update/settings", new { setClone = true, clonePath = other });

        Assert.Equal("feed", before.GetProperty("source").GetString());
        Assert.Equal("clone", chosen.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, chosen.GetProperty("latest").ValueKind); // the release finding is not offered as commits
    }

    [Fact]
    public async Task The_banner_script_names_the_release_and_no_longer_says_it_pulls_in_the_clone_for_everyone()
    {
        await using var ui = new UiFixture(updates: Options(new Feed(), new Runner()));

        var js = await ui.Client.GetStringAsync("/js/update.js");

        Assert.Contains("Release ${status.latest.release} is available", js, StringComparison.Ordinal);
        Assert.Contains("dotnet tool update --global Autopilot", js, StringComparison.Ordinal);
        Assert.DoesNotContain("Update does what you would do by hand: git pull in your clone", js, StringComparison.Ordinal);
    }
}
