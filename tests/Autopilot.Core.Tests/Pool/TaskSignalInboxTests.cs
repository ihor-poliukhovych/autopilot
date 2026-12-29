using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 830: the words of a task signal and which signals the Inbox shows.</summary>
public sealed class TaskSignalInboxTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    private static TaskSignal Signal(string kind, int minute, string? head = "abc", string task = "7") =>
        new(task, kind, TaskSignalKinds.VerdictOf(kind), head, [], [], T0.AddMinutes(minute));

    [Theory]
    [InlineData(TaskSignalKinds.SameFinding, "the same finding is open again on an unchanged head")]
    [InlineData(TaskSignalKinds.GateWithoutApprove, "the gate started without an approve of the reviewer")]
    [InlineData(TaskSignalKinds.NoCommit, "no new commit for hours")]
    [InlineData(TaskSignalKinds.BudgetHalf, "more than half of the budget is used and no gate passed")]
    [InlineData("something-new", "something-new")]
    public void Each_kind_has_its_words_and_an_unknown_kind_is_its_own(string kind, string words) =>
        Assert.Equal(words, TaskSignalKinds.Words(kind));

    [Fact]
    public void One_signal_per_task_the_newest_and_of_two_at_one_time_the_last_written()
    {
        var shown = TaskSignalInbox.Newest(
            [Signal(TaskSignalKinds.NoCommit, 1), Signal(TaskSignalKinds.GateWithoutApprove, 5), Signal(TaskSignalKinds.BudgetHalf, 5), Signal(TaskSignalKinds.NoCommit, 9, task: "8")], []);

        Assert.Equal([("8", TaskSignalKinds.NoCommit), ("7", TaskSignalKinds.BudgetHalf)], shown.Select(s => (s.TaskId, s.Kind)));
    }

    [Fact]
    public void A_dismissal_hides_its_triple_and_everything_as_old_of_that_task_only()
    {
        IReadOnlyList<InboxSignalDismissal> dismissed = [new("7", TaskSignalKinds.BudgetHalf, "abc", T0.AddMinutes(5))];

        Assert.True(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.BudgetHalf, 20), dismissed));
        Assert.True(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.NoCommit, 5), dismissed));
        Assert.False(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.NoCommit, 6), dismissed));
        Assert.False(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.BudgetHalf, 6, head: "def"), dismissed));
        Assert.False(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.BudgetHalf, 1, task: "8"), dismissed));
    }

    [Fact]
    public void A_dismissal_of_an_auto_merge_signal_hides_older_ones_of_its_kind_only()
    {
        IReadOnlyList<InboxSignalDismissal> dismissed = [new("7", TaskSignalKinds.AutoMergeStillOn, "B", T0.AddMinutes(5))];

        Assert.True(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.AutoMergeStillOn, 1, head: "A"), dismissed));
        Assert.False(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.AutoMergeStillOn, 6, head: "A"), dismissed));
        Assert.False(TaskSignalInbox.Hidden(Signal(TaskSignalKinds.AutoMergeNotSwitchedOff, 1, head: "A"), dismissed));
    }

    [Fact]
    public void A_database_from_before_039_gets_inbox_signal_dismissals_from_the_migrations()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-dismiss-" + Guid.NewGuid().ToString("N"));
        try
        {
            var workspace = new Autopilot.Core.Workspace.Workspace(root);
            using (var first = workspace.Open())
            {
                // A workspace from before migration 039: the table is gone and the later migrations are not recorded.
                Db.Execute(first, "DROP TABLE inbox_signal_dismissals");
                Db.Execute(first, "DELETE FROM schema_version WHERE version > 38");
            }

            using var connection = workspace.Open();
            var sql = Assert.Single(Db.Query(connection, r => r.GetString(0), "SELECT sql FROM sqlite_master WHERE name = 'inbox_signal_dismissals'"));
            Assert.Contains("UNIQUE (project_key, work_item_id, kind, head)", sql, StringComparison.Ordinal);
            Assert.Equal("039-store-tables", Assert.Single(Db.Query(connection, r => r.GetString(0), "SELECT name FROM schema_version WHERE version = 39")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void A_dismissal_is_stored_once_per_project_task_kind_and_head()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-dismiss-" + Guid.NewGuid().ToString("N"));
        try
        {
            var workspace = new Autopilot.Core.Workspace.Workspace(root);
            var store = new InboxSignalDismissals(workspace, "demo");
            store.Add("7", TaskSignalKinds.NoCommit, null, T0, T0);
            store.Add("7", TaskSignalKinds.NoCommit, null, T0.AddMinutes(1), T0.AddMinutes(1));

            Assert.Equal(new InboxSignalDismissal("7", TaskSignalKinds.NoCommit, "", T0), Assert.Single(new InboxSignalDismissals(workspace, "demo").List()));
            Assert.Empty(new InboxSignalDismissals(workspace, "other").List());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
