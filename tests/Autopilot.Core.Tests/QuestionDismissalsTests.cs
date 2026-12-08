using Autopilot.Core.Tasks;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>#826: the dismissed Inbox questions are keyed by project, item and the triage they hid.</summary>
public sealed class QuestionDismissalsTests : IDisposable
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public void A_dismissal_hides_only_the_triage_it_hid_and_is_kept_per_project()
    {
        var ws = new Ws(Path.Combine(_temp, "ws"));
        var store = new QuestionDismissals(ws, "a");

        store.Dismiss("9001", T1, "ihor", T1.AddMinutes(5));

        var all = store.All();
        Assert.True(QuestionDismissals.Hides("9001", T1, all));
        Assert.False(QuestionDismissals.Hides("9001", T1.AddHours(1), all));
        Assert.False(QuestionDismissals.Hides("9002", T1, all));
        Assert.Empty(new QuestionDismissals(ws, "b").All());
        Assert.Equal(("9001", T1, "ihor", T1.AddMinutes(5)), Assert.Single(store.List()));
    }

    [Fact]
    public void Dismissing_twice_keeps_one_row_with_the_latest_who_and_Restore_removes_it()
    {
        var store = new QuestionDismissals(new Ws(Path.Combine(_temp, "ws")), "a");

        store.Dismiss("9001", T1, "ihor", T1);
        store.Dismiss("9001", T1, "anna", T1.AddHours(1));

        Assert.Equal("anna", Assert.Single(store.List()).By);
        Assert.True(store.Restore("9001"));
        Assert.False(store.Restore("9001"));
        Assert.Empty(store.All());
    }
}
