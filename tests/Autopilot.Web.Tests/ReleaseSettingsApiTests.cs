using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>Releases, slice 2 (task 198): editing them in Settings, the wrong-target warning, and release-aware counts.</summary>
public sealed class ReleaseSettingsApiTests
{
    private const string Base = "/api/projects/demo";

    private static readonly object TwoReleases = new
    {
        items = new object[]
        {
            new { name = "A", branch = "release/A", state = "current" },
            new { name = "B", branch = "release/B", state = "upcoming", iteration = "Shop\\2026\\B", start = "2026-05-01", end = "2026-05-31" },
        },
        defaultForNewTasks = "B",
    };

    private static async Task<UiFixture> WithReleasesAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (status, body) = await ui.SendAsync(HttpMethod.Put, Base + "/releases", TwoReleases);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        await ui.PostAsync(Base + "/tasks", new { title = "In A", labels = new[] { "release:A" } }); // 1
        await ui.PostAsync(Base + "/tasks", new { title = "In B", labels = new[] { "release:B" } }); // 2
        return ui;
    }

    private static void WriteBase(UiFixture ui, string id)
    {
        var folder = ProjectPaths.RunFolder(ui.RepoFolder, id, ui.Workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, AutopilotPipeline.BaseFileName), "release/B abc123");
    }

    [Fact]
    public async Task Saving_releases_stores_them_with_dates_and_the_default_and_reads_them_back()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, saved) = await ui.SendAsync(HttpMethod.Put, Base + "/releases", TwoReleases);
        var (_, read) = await ui.GetAsync(Base + "/releases");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("B", read.GetProperty("defaultForNewTasks").GetString());
        Assert.Equal("A", read.GetProperty("current").GetString());
        var b = read.GetProperty("releases").EnumerateArray().Last();
        Assert.Equal("Shop\\2026\\B", b.GetProperty("iteration").GetString());
        Assert.Equal("2026-05-01", b.GetProperty("start").GetString());
        Assert.Equal("2026-05-31", b.GetProperty("end").GetString());
        Assert.Equal(JsonValueKind.Object, saved.ValueKind);
    }

    [Fact]
    public async Task A_wrong_definition_is_refused_with_every_problem_and_nothing_is_written()
    {
        await using var ui = await WithReleasesAsync();

        var (status, body) = await ui.SendAsync(HttpMethod.Put, Base + "/releases", new
        {
            items = new object[]
            {
                new { name = "A", branch = "", state = "current" },
                new { name = "a", branch = "x", state = "current" },
            },
            defaultForNewTasks = "zzz",
        });
        var (_, read) = await ui.GetAsync(Base + "/releases");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var problems = string.Join('\n', body.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.Contains("branch is empty", problems, StringComparison.Ordinal);
        Assert.Contains("used twice", problems, StringComparison.Ordinal);
        Assert.Contains("more than one release is current", problems, StringComparison.Ordinal);
        Assert.Contains("defaultForNewTasks", problems, StringComparison.Ordinal);
        Assert.Equal(2, read.GetProperty("releases").GetArrayLength());
        Assert.Equal("B", read.GetProperty("defaultForNewTasks").GetString());
    }

    [Fact]
    public async Task Saving_an_empty_list_removes_the_releases_and_the_default()
    {
        await using var ui = await WithReleasesAsync();

        await ui.SendAsync(HttpMethod.Put, Base + "/releases", new { items = Array.Empty<object>(), defaultForNewTasks = (string?)null });
        var (_, read) = await ui.GetAsync(Base + "/releases");

        Assert.Equal(0, read.GetProperty("releases").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("defaultForNewTasks").ValueKind);
    }

    [Fact]
    public async Task The_switcher_counts_follow_the_release_and_current_means_the_current_release()
    {
        await using var ui = await WithReleasesAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("1", "other", "Gave up.", DateTimeOffset.UtcNow);
        state.Park("2", "other", "Gave up.", DateTimeOffset.UtcNow);

        int Inbox(JsonElement counts) => counts.GetProperty("inbox").GetInt32();
        var all = (await ui.GetAsync(Base + "/counts")).Body;
        var a = (await ui.GetAsync(Base + "/counts?release=A")).Body;
        var b = (await ui.GetAsync(Base + "/counts?release=B")).Body;
        var current = (await ui.GetAsync(Base + "/counts?release=current")).Body;
        var unknown = (await ui.GetAsync(Base + "/counts?release=nope")).Body;

        Assert.Equal(2, Inbox(all));
        Assert.Equal(1, Inbox(a));
        Assert.Equal(1, Inbox(b));
        Assert.Equal(1, Inbox(current));
        Assert.Equal(2, Inbox(unknown));
    }

    [Fact]
    public async Task The_pool_task_list_and_its_counts_follow_the_release()
    {
        await using var ui = await WithReleasesAsync();
        await ui.PostAsync(Base + "/pool", new { id = "1" });
        await ui.PostAsync(Base + "/pool", new { id = "2" });

        var all = (await ui.GetAsync(Base + "/pool/tasks")).Body;
        var b = (await ui.GetAsync(Base + "/pool/tasks?release=B")).Body;

        Assert.Equal(2, all.GetProperty("tasks").GetArrayLength());
        var only = Assert.Single(b.GetProperty("tasks").EnumerateArray());
        Assert.Equal("2", only.GetProperty("id").GetString());
        Assert.Equal(1, b.GetProperty("counts").GetProperty("queue").GetInt32());
    }

    [Fact]
    public async Task A_run_that_did_not_target_the_branch_of_its_tasks_release_is_flagged_and_a_matching_one_is_not()
    {
        await using var ui = await WithReleasesAsync();
        var runs = new RunStore(ui.Workspace, "demo");
        var wrong = runs.Record(new ImplementResult("1", ImplementOutcome.Rejected, "no", "autopilot/1", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        var right = runs.Record(new ImplementResult("2", ImplementOutcome.Rejected, "no", "autopilot/2", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        WriteBase(ui, "1");
        WriteBase(ui, "2");

        var (_, flagged) = await ui.GetAsync($"{Base}/runs/{wrong.Id}");
        var (_, clean) = await ui.GetAsync($"{Base}/runs/{right.Id}");

        Assert.Contains("release A (release/A)", flagged.GetProperty("targetWarning").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, clean.GetProperty("targetWarning").ValueKind);
    }
}
