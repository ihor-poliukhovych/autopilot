using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 681: regression links record a sign of trouble after a merge; they change no trust level, gate or park.</summary>
public sealed class RegressionLinkTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;

    public RegressionLinkTests() => _workspace = new Ws(Path.Combine(_temp, "ws"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private RegressionStore Store(string project = "demo") => new(_workspace, project);

    private LocalTaskService Tasks(string project = "demo") => new(_workspace, project);

    private void Merged(string id, TimeSpan ago, string project = "demo")
    {
        using var connection = _workspace.Open();
        Db.Execute(connection,
            "INSERT INTO pool_integration_merges (project_key, branch, work_item_id, task_branch, commit_sha, merged_at) VALUES ($k, 'integration/x', $i, $t, 'abc', $at)",
            ("$k", project), ("$i", id), ("$t", "autopilot/" + id), ("$at", Db.Stamp(DateTimeOffset.UtcNow - ago)));
    }

    private List<(string Id, string Kind, string Source)> Links()
    {
        using var connection = _workspace.Open();
        return Db.Query(connection, r => (r.GetString(0), r.GetString(1), r.GetString(2)),
            "SELECT work_item_id, kind, source FROM regression_links ORDER BY id");
    }

    [Fact]
    public void Migration_026_creates_the_table_with_the_columns_of_a_link()
    {
        using var connection = _workspace.Open();
        var columns = Db.Query(connection, r => r.GetString(1), "PRAGMA table_info(regression_links)");
        Assert.Equal(["id", "project_key", "work_item_id", "kind", "source", "recorded_at"], columns);
        Assert.True(Ws.LatestVersion >= 26);
    }

    [Fact]
    public void A_merge_undone_is_stored_as_one_link()
    {
        Assert.True(Store().Record("7", RegressionKinds.MergeUndone));

        Assert.Equal([("7", "merge-undone", "")], Links());
    }

    [Fact]
    public void A_failed_check_after_the_merge_is_stored_as_a_verify_failed_link()
    {
        new PoolStateStore(_workspace, "demo").RecordRegression("7", RegressionKinds.VerifyFailed);

        Assert.Equal([("7", "verify-failed", "")], Links());
    }

    [Fact]
    public void The_message_of_a_failed_check_after_a_merge_is_a_merge_undone_park_and_an_infrastructure_one_is_not()
    {
        var failed = $"{IntegrationService.VerifyFailedPrefix} 7 into integration/x; the merge was undone. Failed Foo.Bar";
        var infrastructure = $"{IntegrationService.VerifyFailedPrefix} 7 into integration/x; the merge was undone. The worktree is locked.";

        Assert.Equal(ParkCode.MergeUndone, ParkCodes.ForText(failed, ParkCode.Interrupted));
        Assert.Equal(ParkCode.MergeUndoneInfrastructure, ParkCodes.ForText(infrastructure, ParkCode.Interrupted));
    }

    [Fact]
    public void Reopening_a_task_merged_within_14_days_stores_one_reopened_link()
    {
        var task = Tasks().Add("Feature");
        Merged(task.Number.ToString(), TimeSpan.FromDays(3));
        Tasks().Close(task.Number);

        Tasks().Reopen(task.Number);

        Assert.Equal([(task.Number.ToString(), "reopened", "")], Links());
        Assert.Equal(1, Store().CountFor(task.Number.ToString()));
    }

    [Fact]
    public void Reopening_a_task_merged_more_than_14_days_ago_or_never_merged_stores_none()
    {
        var old = Tasks().Add("Old");
        var never = Tasks().Add("Never merged");
        Merged(old.Number.ToString(), TimeSpan.FromDays(14) + TimeSpan.FromMinutes(1));
        foreach (var number in new[] { old.Number, never.Number })
        {
            Tasks().Close(number);
            Tasks().Reopen(number);
        }

        Assert.Empty(Links());
    }

    [Fact]
    public void Closing_a_merged_task_stores_nothing()
    {
        var task = Tasks().Add("Feature");
        Merged(task.Number.ToString(), TimeSpan.FromDays(1));

        Tasks().Close(task.Number);

        Assert.Empty(Links());
    }

    [Fact]
    public void A_bug_task_naming_a_recently_merged_task_stores_a_link_with_its_own_number_as_source()
    {
        var merged = Tasks().Add("Feature");
        Merged(merged.Number.ToString(), TimeSpan.FromDays(2));

        var inTitle = Tasks().Add($"Crash after #{merged.Number}", null, ["bug"]);
        var inBody = Tasks().Add("Crash", $"It started with the change of #{merged.Number}.", ["Bug"]);

        Assert.Equal(
            [(merged.Number.ToString(), "bug-task", inTitle.Number.ToString()), (merged.Number.ToString(), "bug-task", inBody.Number.ToString())],
            Links());
    }

    [Fact]
    public void A_bug_task_naming_an_old_or_never_merged_task_or_without_the_bug_label_stores_none()
    {
        var old = Tasks().Add("Old");
        var recent = Tasks().Add("Recent");
        var never = Tasks().Add("Never");
        Merged(old.Number.ToString(), TimeSpan.FromDays(20));
        Merged(recent.Number.ToString(), TimeSpan.FromDays(1));

        Tasks().Add($"Broken since #{old.Number} and #{never.Number}", null, ["bug"]);
        Tasks().Add($"Not a bug label: #{recent.Number}", null, ["chore"]);

        Assert.Empty(Links());
    }

    [Fact]
    public void A_bug_task_that_names_a_task_twice_or_two_tasks_stores_one_link_each()
    {
        var a = Tasks().Add("A");
        var b = Tasks().Add("B");
        Merged(a.Number.ToString(), TimeSpan.FromDays(1));
        Merged(b.Number.ToString(), TimeSpan.FromDays(1));

        var bug = Tasks().Add($"#{a.Number} and #{a.Number} and #{b.Number}", null, ["bug"]);

        Assert.Equal(
            [(a.Number.ToString(), "bug-task", bug.Number.ToString()), (b.Number.ToString(), "bug-task", bug.Number.ToString())],
            Links());
    }

    [Fact]
    public void The_14_day_boundary_includes_exactly_14_days_and_excludes_more()
    {
        var now = DateTimeOffset.UtcNow;
        using (var connection = _workspace.Open())
        {
            foreach (var (id, at) in new[] { ("1", now.AddDays(-14)), ("2", now.AddDays(-14).AddSeconds(-1)), ("3", now.AddDays(-13)) })
            {
                Db.Execute(connection,
                    "INSERT INTO pool_integration_merges (project_key, branch, work_item_id, task_branch, commit_sha, merged_at) VALUES ('demo', 'b', $i, 't', 'c', $at)",
                    ("$i", id), ("$at", Db.Stamp(at)));
            }
        }

        Assert.True(Store().RecordReopened("1", now));
        Assert.False(Store().RecordReopened("2", now));
        Assert.True(Store().RecordReopened("3", now));
        Assert.Equal(0, Store().RecordBugTask(9, "Bug in #2", null, now));
        Assert.Equal(1, Store().RecordBugTask(10, "Bug in #1", null, now));
    }

    [Fact]
    public void The_same_event_twice_is_one_link_and_another_source_is_another_link()
    {
        Assert.True(Store().Record("7", RegressionKinds.BugTask, "12"));
        Assert.False(Store().Record("7", RegressionKinds.BugTask, "12"));
        Assert.True(Store().Record("7", RegressionKinds.BugTask, "13"));
        Assert.True(Store().Record("7", RegressionKinds.Reopened));
        Assert.False(Store().Record("7", RegressionKinds.Reopened));

        Assert.Equal(3, Store().CountFor("7"));
    }

    [Fact]
    public void Run_stats_and_the_count_per_task_show_the_links_and_are_zero_without_links()
    {
        var runs = new RunStore(_workspace, "demo");
        Assert.Equal(0, runs.Stats().Regressions);
        Assert.Equal(0, Store().CountFor("5"));

        Store().Record("5", RegressionKinds.MergeUndone);
        Store().Record("5", RegressionKinds.Reopened);
        Store().Record("6", RegressionKinds.VerifyFailed);
        Store("other").Record("5", RegressionKinds.MergeUndone);

        Assert.Equal(3, runs.Stats().Regressions);
        Assert.Equal(2, Store().CountFor("5"));
        Assert.Equal(0, Store().CountFor("99"));
        Assert.Equal(2, Store().Counts()["5"]);
        Assert.Equal(1, Store().Counts()["6"]);
    }

    [Fact]
    public void Links_of_another_project_do_not_count_for_a_merge_of_this_one()
    {
        var task = Tasks("other").Add("Feature");
        Merged(task.Number.ToString(), TimeSpan.FromDays(1), "other");
        Tasks().Add($"Bug in #{task.Number}", null, ["bug"]);

        Assert.Equal(0, Store().Total());
    }
}
