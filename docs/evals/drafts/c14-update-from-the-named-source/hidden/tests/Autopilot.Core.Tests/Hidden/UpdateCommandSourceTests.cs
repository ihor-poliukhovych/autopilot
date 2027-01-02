using Autopilot.Core.Updates;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c14: the update installs only from the package source it names.</summary>
public sealed class UpdateCommandSourceTests
{
    [Fact]
    public void The_update_commands_name_the_source_with_source_and_never_add_a_source()
    {
        Assert.Contains(" --source ", UpdateService.FeedCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("--add-source", UpdateService.FeedCommand, StringComparison.Ordinal);

        var fromFolder = UpdateService.CommandFor("0.9.0-main.1234", "artifacts");

        Assert.Contains("--source artifacts", fromFolder, StringComparison.Ordinal);
        Assert.Contains("--version 0.9.0-main.1234", fromFolder, StringComparison.Ordinal);
        Assert.DoesNotContain("--add-source", fromFolder, StringComparison.Ordinal);
        Assert.Equal(UpdateService.FeedCommand, UpdateService.CommandFor("0.9.0", null));
    }
}
