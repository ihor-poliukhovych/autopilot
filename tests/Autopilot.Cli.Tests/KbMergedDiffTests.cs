using Autopilot.Cli.Commands;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests;

public sealed class KbMergedDiffTests
{
    [Fact]
    public void The_merged_diff_of_a_task_starts_git_through_the_resolver()
    {
        using var temp = new TempFolder();
        var starts = 0;
        using var watch = GitExecutable.Observe(_ => starts++);

        KbCommand.MergedDiff(temp.Path, "1");

        Assert.Equal(1, starts);
    }
}
