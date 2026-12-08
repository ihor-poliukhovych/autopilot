using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot inbox dismiss|restore</c> (#826): the CLI side of dismissing an Inbox question.</summary>
public sealed class InboxCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly List<TestRepo> _repos = [];

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
        foreach (var repo in _repos)
        {
            repo.Dispose();
        }
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> ProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["README.md"] = "x\n" });
        _repos.Add(repo);
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        return repo;
    }

    private async Task AskAsync(TestRepo repo, WorkItem item)
    {
        var store = new TriageStore(repo.Root, new Workspace(_temp.Combine("ws")).ProjectFolder("demo"));
        await store.SaveAsync(item, new TriageResult(TriageLabel.NeedsHuman, "Is it done?", [], RiskLevel.Low), CancellationToken.None);
    }

    [Fact]
    public async Task Dismiss_hides_the_question_of_a_local_task_and_leaves_a_history_entry_and_restore_undoes_it()
    {
        var repo = await ProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Sort it", "--project", "demo")).Exit);
        var workspace = new Workspace(_temp.Combine("ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        await AskAsync(repo, LocalTaskWorkItemSource.ToItem(tasks.Get(1)!));

        var dismissed = await RunAsync("inbox", "dismiss", "question", "1", "--project", "demo");

        Assert.Equal(0, dismissed.Exit);
        Assert.Contains("Dismissed the question of 1", dismissed.Out, StringComparison.Ordinal);
        var row = Assert.Single(new QuestionDismissals(workspace, "demo").List());
        Assert.Equal("1", row.ItemId);
        Assert.Contains(tasks.Show(1)!.History, e => e.Summary.StartsWith("Question dismissed by ", StringComparison.Ordinal));
        Assert.False(tasks.Get(1)!.Closed);

        var restored = await RunAsync("inbox", "restore", "question", "1", "--project", "demo");

        Assert.Equal(0, restored.Exit);
        Assert.Contains("Restored", restored.Out, StringComparison.Ordinal);
        Assert.Empty(new QuestionDismissals(workspace, "demo").List());
        Assert.Contains("had no dismissed question", (await RunAsync("inbox", "restore", "question", "1", "--project", "demo")).Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dismiss_of_an_item_that_is_not_a_local_task_only_stores_the_row_and_an_item_without_a_question_is_refused()
    {
        var repo = await ProjectAsync();
        await AskAsync(repo, new WorkItem("9001", "Tracker item", "Body", []));

        Assert.Equal(0, (await RunAsync("inbox", "dismiss", "question", "9001", "--project", "demo")).Exit);
        Assert.Equal("9001", Assert.Single(new QuestionDismissals(new Workspace(_temp.Combine("ws")), "demo").List()).ItemId);

        var none = await RunAsync("inbox", "dismiss", "question", "777", "--project", "demo");
        Assert.NotEqual(0, none.Exit);
        Assert.Contains("no question", none.Err + none.Out, StringComparison.Ordinal);

        var other = await RunAsync("inbox", "dismiss", "parked", "9001", "--project", "demo");
        Assert.NotEqual(0, other.Exit);
    }
}
