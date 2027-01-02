using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Every parked card has an ending (D-069): each endpoint takes the card out of the Inbox.</summary>
public sealed class ParkedEndingsApiTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    private static async Task<(UiFixture Ui, LocalTaskService Tasks, PoolStateStore State)> ParkedAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("parked task"); // 1
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("1", "other", "The merge gate rejected the change (1 finding(s)):\n- [evidence.review] x\nThe reviewer asked for:\n- Add a test for X", DateTimeOffset.UtcNow);
        return (ui, tasks, state);
    }

    private static async Task<string[]> InboxIdsAsync(UiFixture ui)
    {
        var (_, items) = await ui.GetAsync(Inbox);
        return [.. items.EnumerateArray().Select(e => e.GetProperty("id").GetString()!)];
    }

    [Fact]
    public async Task A_parked_card_carries_a_one_line_leftover_from_the_reviewers_first_request()
    {
        var (ui, _, _) = await ParkedAsync();
        await using var _ui = ui;

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Equal("Add a test for X", Assert.Single(items.EnumerateArray()).GetProperty("leftover").GetString());
    }

    [Fact]
    public async Task A_parked_card_names_who_must_approve_from_the_gate_report_and_stays_plain_without_one()
    {
        var (ui, _, _) = await ParkedAsync();
        await using var _ui = ui;
        var (_, before) = await ui.GetAsync(Inbox);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, Assert.Single(before.EnumerateArray()).GetProperty("approval").ValueKind);

        var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(ui.RepoFolder, "1", ui.Workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(folder);
        var line = "sensitive: 2 people needed, one from payments. A person still merges.";
        await File.WriteAllTextAsync(Path.Combine(folder, "gate.json"), System.Text.Json.JsonSerializer.Serialize(new { approval = new { tier = "sensitive", line } }));

        var (_, after) = await ui.GetAsync(Inbox);

        Assert.Equal(line, Assert.Single(after.EnumerateArray()).GetProperty("approval").GetString());
    }

    [Fact]
    public void The_leftover_is_the_first_line_of_a_plain_reason_and_is_cut_to_one_line()
    {
        Assert.Equal("The implementer made no changes.", ParkedEndings.Leftover("The implementer made no changes.\nmore"));
        Assert.True(ParkedEndings.Leftover(new string('x', 500)).Length <= 200);
        Assert.Equal(string.Empty, ParkedEndings.Leftover(null));
    }

    [Fact]
    public async Task Unpark_refuses_a_task_whose_open_dependency_is_not_in_the_pool_and_leaves_it_parked()
    {
        var (ui, tasks, state) = await ParkedAsync();
        await using var _ui = ui;
        tasks.Add("dependency"); // 2, open, not in the pool
        tasks.ChangeLabels(1, ["depends-on:2"], null);

        var (status, body) = await ui.PostAsync("/api/projects/demo/pool/parked/1/unpark");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, status);
        Assert.Contains("1 waits for 2, which is not in the pool: add 2 first", body.ToString(), StringComparison.Ordinal);
        Assert.Contains(state.Parked(), p => p.WorkItemId == "1");
        Assert.Empty(new PoolService(ui.Workspace, "demo").List());

        new PoolService(ui.Workspace, "demo").Add("2");
        var (ok, _) = await ui.PostAsync("/api/projects/demo/pool/parked/1/unpark");

        Assert.Equal(System.Net.HttpStatusCode.OK, ok);
        Assert.DoesNotContain(state.Parked(), p => p.WorkItemId == "1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adding_a_parked_task_to_the_pool_takes_its_parked_entry_away_but_approves_no_held_assertion(bool byGroupRun)
    {
        var (ui, tasks, state) = await ParkedAsync();
        await using var _ui = ui;
        tasks.Add("group"); // 2
        tasks.SetParent(1, 2);
        var change = new Autopilot.Core.Gate.AssertionChange("tests/OldTests.cs", "Assert.Equal(3, X.Count);", "Assert.Equal(4, X.Count);");
        var approvals = new Autopilot.Core.Gate.AssertionApprovalStore(ui.Workspace.ProjectFolder("demo"));
        approvals.Hold("1", "abc123", [change], DateTimeOffset.UtcNow);
        state.Park("1", "other", Autopilot.Core.Gate.AssertionApprovals.HoldReason([change]), DateTimeOffset.UtcNow, ParkCode.AssertionChanges);

        var (status, _) = byGroupRun
            ? await ui.PostAsync("/api/projects/demo/pool/group/2/run", new { })
            : await ui.PostAsync("/api/projects/demo/pool", new { id = "1" });

        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        Assert.Contains(new PoolService(ui.Workspace, "demo").List(), e => e.WorkItemId == "1");
        Assert.Empty(state.Parked());
        Assert.NotNull(approvals.Pending("1"));
        Assert.NotEmpty(Autopilot.Core.Gate.AssertionApprovals.Unapproved([change], "1", null, approvals));
    }

    [Fact]
    public async Task Retry_with_a_note_adds_the_comment_resets_the_retries_and_the_card_leaves()
    {
        var (ui, tasks, state) = await ParkedAsync();
        await using var _ui = ui;
        state.SetFailures("1", 2, DateTimeOffset.UtcNow);
        Assert.True(state.Failures("1") > 0);

        var (status, _) = await ui.PostAsync("/api/projects/demo/pool/parked/1/retry", new { text = "Use the new helper." });

        Assert.True((int)status < 300);
        Assert.Contains(tasks.Show(1)!.Comments, c => c.Body.Contains("Use the new helper.", StringComparison.Ordinal));
        Assert.Equal(0, state.Failures("1"));
        Assert.Empty(await InboxIdsAsync(ui));
        Assert.Contains(new PoolService(ui.Workspace, "demo").List(), e => e.WorkItemId == "1");
    }

    [Fact]
    public async Task A_task_held_for_assertion_changes_shows_the_list_and_one_click_approval_records_it_and_puts_the_task_back()
    {
        var (ui, _, state) = await ParkedAsync();
        await using var _ui = ui;
        var change = new Autopilot.Core.Gate.AssertionChange("tests/OldTests.cs", "Assert.Equal(3, X.Count);", "Assert.Equal(4, X.Count);");
        var approvals = new Autopilot.Core.Gate.AssertionApprovalStore(ui.Workspace.ProjectFolder("demo"));
        approvals.Hold("1", "abc123", [change], DateTimeOffset.UtcNow);
        state.Park("1", "other", Autopilot.Core.Gate.AssertionApprovals.HoldReason([change]), DateTimeOffset.UtcNow, ParkCode.AssertionChanges);

        var (_, items) = await ui.GetAsync(Inbox);
        var listed = Assert.Single(items.EnumerateArray()).GetProperty("assertionChanges").EnumerateArray().Single();
        Assert.Equal("Assert.Equal(4, X.Count);", listed.GetProperty("new").GetString());

        var (status, _) = await ui.PostAsync("/api/projects/demo/pool/parked/1/approve-assertions", new { });

        Assert.True((int)status < 300);
        Assert.Empty(await InboxIdsAsync(ui));
        Assert.Contains(new PoolService(ui.Workspace, "demo").List(), e => e.WorkItemId == "1");
        Assert.Empty(Autopilot.Core.Gate.AssertionApprovals.Unapproved([change], "1", null, approvals));
        Assert.NotEmpty(Autopilot.Core.Gate.AssertionApprovals.Unapproved([change], "2", null, approvals));
    }

    [Fact]
    public async Task A_proposed_acceptance_test_removal_shows_in_the_inbox_and_one_confirmation_removes_the_test()
    {
        var ui = new UiFixture();
        await using var _ui = ui;
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var task = tasks.Add("List page", "Story.\n\n## Acceptance tests\n\n- shows the books\n- sorts by title");
        var store = new Autopilot.Core.Local.TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await store.SaveAsync(new Autopilot.Core.WorkItem(task.Id, task.Title, task.Body, []),
            new Autopilot.Core.TriageResult(Autopilot.Core.TriageLabel.AgentReady, "ok", ["c"], Autopilot.Core.RiskLevel.Low) { RemoveAcceptanceTests = [2] }, default);

        var (_, items) = await ui.GetAsync(Inbox);
        var card = items.EnumerateArray().Single(e => e.GetProperty("kind").GetString() == "at-removal");
        Assert.Equal("sorts by title", card.GetProperty("proposedRemovals").EnumerateArray().Single().GetProperty("text").GetString());
        Assert.Equal(2, tasks.Get(1)!.AcceptanceTests.Count);

        var (status, _) = await ui.PostAsync("/api/projects/demo/inbox/at-removal/1/confirm", new { });

        Assert.True((int)status < 300);
        Assert.Equal(["shows the books"], tasks.Get(1)!.AcceptanceTests);
        Assert.Empty(await InboxIdsAsync(ui));
    }

    [Fact]
    public async Task Retry_without_a_note_is_refused_and_the_card_stays()
    {
        var (ui, _, _) = await ParkedAsync();
        await using var _ui = ui;

        var (status, _) = await ui.PostAsync("/api/projects/demo/pool/parked/1/retry", new { text = " " });

        Assert.True((int)status >= 400);
        Assert.Equal(["1"], await InboxIdsAsync(ui));
    }

    [Theory]
    [InlineData("close-done")]
    [InlineData("close-not-needed")]
    public async Task Close_ends_the_task_leaves_the_pool_and_the_card_leaves(string ending)
    {
        var (ui, tasks, _) = await ParkedAsync();
        await using var _ui = ui;
        new PoolService(ui.Workspace, "demo").Add("1");

        await ui.PostAsync($"/api/projects/demo/pool/parked/1/{ending}");

        Assert.True(tasks.Get(1)!.Closed);
        Assert.Empty(new PoolService(ui.Workspace, "demo").List());
        Assert.Empty(await InboxIdsAsync(ui));
    }

    [Fact]
    public async Task Take_it_myself_labels_the_task_person_removes_it_from_the_pool_and_the_card_leaves()
    {
        var (ui, tasks, _) = await ParkedAsync();
        await using var _ui = ui;
        new PoolService(ui.Workspace, "demo").Add("1");

        await ui.PostAsync("/api/projects/demo/pool/parked/1/take");

        Assert.Contains("person", tasks.Get(1)!.Labels);
        Assert.False(tasks.Get(1)!.Closed);
        Assert.Empty(new PoolService(ui.Workspace, "demo").List());
        Assert.Empty(await InboxIdsAsync(ui));
    }

    [Fact]
    public async Task The_master_may_retry_and_close_with_its_reason_in_the_decisions_but_never_take_it()
    {
        var (ui, tasks, state) = await ParkedAsync();
        await using var _ui = ui;
        var pool = new PoolService(ui.Workspace, "demo");

        Assert.Throws<InvalidOperationException>(() => ParkedEndings.TakeIt(tasks, state, pool, 1, "master", EndingActor.Master));
        Assert.DoesNotContain("person", tasks.Get(1)!.Labels);
        Assert.Single(state.Parked());

        ParkedEndings.RetryWithNote(tasks, state, pool, 1, "Try the other helper.", "master", EndingActor.Master, "The cause was a wrong helper.");
        Assert.Empty(state.Parked());
        state.Park("1", "other", "again", DateTimeOffset.UtcNow);
        ParkedEndings.Close(tasks, state, pool, 1, true, "master", EndingActor.Master, "The change is on main already.");

        Assert.True(tasks.Get(1)!.Closed);
        var decisions = state.Decisions();
        Assert.Contains(decisions, d => d.Answer.StartsWith("Retry with a note", StringComparison.Ordinal) && d.Reason == "The cause was a wrong helper.");
        Assert.Contains(decisions, d => d.Answer == "Close as done" && d.Reason == "The change is on main already.");
    }
}
