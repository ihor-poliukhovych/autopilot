using System.Net;
using System.Text.Json;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>#823: "Propose links" in the group run summary: the planner run, Confirm with the checked links, refused circles, and Autopilot mode.</summary>
public sealed class GroupLinkPlanTests
{
    private const string Tasks = "/api/projects/demo/tasks";
    private const string Group = "/api/projects/demo/pool/group/{0}";

    // 1 (group) with 2 (adds the API), 3 (uses it), 4 (unrelated)
    private static async Task<UiFixture> GroupAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= 4; i++)
        {
            await ui.PostAsync(Tasks, new { title = "Task " + i });
        }

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        foreach (var n in new[] { 2, 3, 4 })
        {
            tasks.SetParent(n, 1);
        }

        return ui;
    }

    private static string Labels(UiFixture ui, int n) => string.Join(",", new LocalTaskService(ui.Workspace, "demo").Get(n)!.Labels);

    [Fact]
    public async Task Propose_links_starts_one_planner_process_over_the_open_tasks_and_changes_nothing()
    {
        await using var ui = await GroupAsync();

        var (status, body) = await ui.PostAsync(string.Format(Group, 1) + "/link-plan", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        var token = body.GetProperty("token").GetString()!;
        var launched = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
        Assert.Equal(["pool", "link-plan"], launched.Skip(launched.IndexOf("pool")).Take(2));
        Assert.Equal("2,3,4", launched[launched.IndexOf("--ids") + 1]);
        Assert.Equal(token, launched[launched.IndexOf("--token") + 1]);
        var (_, running) = await ui.GetAsync(string.Format(Group, 1) + "/link-plan/" + token);
        Assert.Equal("running", running.GetProperty("state").GetString());
        Assert.All([2, 3, 4], n => Assert.Equal(string.Empty, Labels(ui, n)));
    }

    [Fact]
    public async Task The_result_of_the_planner_run_is_read_back_with_its_refused_links()
    {
        await using var ui = await GroupAsync();
        var (_, started) = await ui.PostAsync(string.Format(Group, 1) + "/link-plan", new { });
        var token = started.GetProperty("token").GetString()!;
        new LinkPlanStore(ui.Workspace, "demo").Complete(token,
            new LinkPlan([new ProposedLink("3", "2", "3 calls the API 2 adds.")], [new RefusedLink("2", "3", "x", "It would close a dependency circle.")]));

        var (_, result) = await ui.GetAsync(string.Format(Group, 1) + "/link-plan/" + token);

        Assert.Equal("done", result.GetProperty("state").GetString());
        Assert.Equal("3 calls the API 2 adds.", result.GetProperty("links")[0].GetProperty("reason").GetString());
        Assert.Contains("circle", result.GetProperty("refused")[0].GetProperty("why").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync(string.Format(Group, 1) + "/link-plan/" + LinkPlanStore.NewToken())).Item1);
    }

    [Fact]
    public async Task Confirm_adds_only_the_checked_links_and_a_circle_is_refused_with_no_label()
    {
        await using var ui = await GroupAsync();
        new LocalTaskService(ui.Workspace, "demo").ChangeLabels(2, ["depends-on:4"], null);   // 2 already depends on 4

        var (status, body) = await ui.PostAsync(string.Format(Group, 1) + "/links", new
        {
            links = new[] { new { task = "3", dependsOn = "2", reason = "uses it" }, new { task = "4", dependsOn = "2", reason = "closes a circle" } },
        });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("depends-on:2", Labels(ui, 3));
        Assert.Equal("depends-on:4", Labels(ui, 2));
        Assert.Equal(string.Empty, Labels(ui, 4));
        Assert.Equal(1, body.GetProperty("added").GetArrayLength());
        Assert.Contains("circle", body.GetProperty("refused")[0].GetProperty("why").GetString());
    }

    [Fact]
    public async Task Cancel_adds_no_label_because_nothing_is_sent_before_confirm()
    {
        await using var ui = await GroupAsync();
        await ui.PostAsync(string.Format(Group, 1) + "/link-plan", new { });

        Assert.All([2, 3, 4], n => Assert.Equal(string.Empty, Labels(ui, n)));
    }

    [Fact]
    public async Task A_group_run_names_its_tasks_for_the_planner_only_in_autopilot_mode()
    {
        await using var ui = await GroupAsync();
        await ui.PostAsync(string.Format(Group, 1) + "/run", new { });
        Assert.DoesNotContain("--link-tasks", Assert.Single(ui.Launcher.Launched).Arguments);

        new WorkspaceSettings(ui.Workspace).SetAutopilotMode(true);
        ui.Launcher.Launched.Clear();
        await ui.PostAsync(string.Format(Group, 1) + "/run", new { });

        var args = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
        Assert.Equal("2,3,4", args[args.IndexOf("--link-tasks") + 1]);
    }

    [Fact]
    public async Task A_group_of_one_open_task_has_no_links_to_propose()
    {
        await using var ui = await GroupAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Close(3);
        tasks.Close(4);

        var (status, _) = await ui.PostAsync(string.Format(Group, 1) + "/link-plan", new { });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public void The_summary_dialog_proposes_links_and_confirm_adds_only_the_checked_ones_before_the_run()
    {
        if (TasksHarness.Run("group-link-proposals") is not { } r) return;

        Assert.Equal(["Propose links", "Confirm", "Cancel"], r.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()));
        Assert.Equal(["#12 depends on #11"], r.GetProperty("proposals").EnumerateArray().Select(p => p.GetString()));
        Assert.Contains("circle", r.GetProperty("refused").GetString());
        Assert.Equal(["POST /pool/group/10/link-plan"], r.GetProperty("writesBefore").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal(["POST /pool/group/10/link-plan", "POST /pool/group/10/links", "POST /pool/group/10/run"], r.GetProperty("writesAfter").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal(1, r.GetProperty("sentLinks").GetArrayLength());
        Assert.Equal(["POST /pool/group/10/link-plan"], r.GetProperty("writesCancel").EnumerateArray().Select(w => w.GetString()));
    }
}
