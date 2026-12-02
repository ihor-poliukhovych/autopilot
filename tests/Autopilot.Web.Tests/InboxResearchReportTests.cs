using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>A research task with a written report is an Inbox item until a person closes the task.</summary>
public sealed class InboxResearchReportTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    private static void WriteReport(UiFixture ui, int number)
    {
        var folder = Path.Combine(ui.Workspace.ProjectFolder("demo"), "research");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, number + ".md"), "# Report");
    }

    [Fact]
    public async Task A_research_task_with_a_report_shows_as_report_ready_with_the_path()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Study it", "Question.", ["research"]);
        WriteReport(ui, task.Number);

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("report", item.GetProperty("kind").GetString());
        Assert.Equal(task.Number.ToString(), item.GetProperty("id").GetString());
        Assert.Contains(task.Number + ".md", item.GetProperty("parkReason").GetString());
    }

    [Fact]
    public async Task A_research_task_without_a_report_is_not_in_the_inbox()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("Study it", "Question.", ["research"]);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }

    [Fact]
    public async Task A_report_leaves_the_inbox_when_the_task_is_closed()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var task = tasks.Add("Study it", "Question.", ["research"]);
        WriteReport(ui, task.Number);
        tasks.Close(task.Number);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }

    [Fact]
    public async Task A_task_without_the_research_label_and_a_file_of_that_name_is_not_a_report()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Plain task", "Body.");
        WriteReport(ui, task.Number);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }
}
