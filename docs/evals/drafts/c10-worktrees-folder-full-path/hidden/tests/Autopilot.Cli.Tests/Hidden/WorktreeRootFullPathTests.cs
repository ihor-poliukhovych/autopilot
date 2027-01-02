using Autopilot.Core.Git;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests.Hidden;

/// <summary>
/// Hidden acceptance test of case c10: on Linux the default worktree root is a full path also when the data folder
/// (~/.local/share) does not exist yet. It changes the environment of the process, so it runs with no other test.
/// </summary>
[Collection(ProcessStateCollection.Name)]
public sealed class WorktreeRootFullPathTests
{
    [Fact]
    public void The_default_worktree_root_is_a_full_path_when_the_data_folder_does_not_exist()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var home = Path.Combine(Path.GetTempPath(), "autopilot-tests", "home-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        var oldHome = Environment.GetEnvironmentVariable("HOME");
        var oldData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", null);

            var root = GitClient.DefaultWorktreeRoot(Path.GetTempPath());

            Assert.True(Path.IsPathFullyQualified(root), root);
            Assert.StartsWith(home, root, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", oldHome);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", oldData);
            Directory.Delete(home, recursive: true);
        }
    }
}
