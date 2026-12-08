using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Tests;

/// <summary>Task 917: --no-publish keeps the draft local without changing where the work item is read from.</summary>
public sealed class ImplementNoPublishTests
{
    private static AutopilotConfig TrackerPublisher() => new()
    {
        Modules = new ModulesConfig
        {
            Publisher = new ModuleConfig { Type = "azure-devops" },
        },
    };

    [Fact]
    public async Task No_publish_with_a_tracker_publisher_uses_the_local_publisher_and_keeps_the_work_item_source()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });

        var (items, publisher) = ProjectServices.SelectModules(repo.Root, TrackerPublisher(), null, null, localSource: false, noPublish: true);

        Assert.IsType<LocalPublisher>(publisher);
        Assert.IsType<LocalWorkItemSource>(items);
    }

    [Fact]
    public void The_line_before_the_run_says_where_the_draft_goes()
    {
        var tracker = TrackerPublisher();

        Assert.Equal("The draft goes to the azure-devops publisher when the gate passes (use --no-publish to keep it local).", ProjectServices.DraftDestination(tracker, localSource: false, noPublish: false));
        Assert.Contains("--no-publish", ProjectServices.DraftDestination(tracker, localSource: false, noPublish: true), StringComparison.Ordinal);
        Assert.Contains("stays local", ProjectServices.DraftDestination(tracker, localSource: false, noPublish: true), StringComparison.Ordinal);
        Assert.Contains("--source local", ProjectServices.DraftDestination(tracker, localSource: true, noPublish: false), StringComparison.Ordinal);
        Assert.Contains("stays local", ProjectServices.DraftDestination(new AutopilotConfig(), localSource: false, noPublish: false), StringComparison.Ordinal);
    }
}
