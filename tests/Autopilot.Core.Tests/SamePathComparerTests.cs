using Autopilot.Core.Paths;

namespace Autopilot.Core.Tests;

public sealed class SamePathComparerTests
{
    [Fact]
    public void A_path_through_a_symbolic_link_is_the_same_place_as_the_real_path()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-samepath-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "real");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(Path.Combine(real, "repo"));
        try
        {
            try
            {
                Directory.CreateSymbolicLink(link, real);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return; // No right to create links here (Windows without developer mode); Linux and macOS run it.
            }

            // The same shape as macOS: the temp folder is a link (/var -> /private/var) and git reports the real path.
            Assert.True(SamePathComparer.Same(Path.Combine(link, "repo"), Path.Combine(real, "repo")));
            Assert.True(SamePathComparer.Same(Path.Combine(real, "repo") + Path.DirectorySeparatorChar, Path.Combine(link, "repo")));
            Assert.False(SamePathComparer.Same(Path.Combine(link, "repo"), Path.Combine(real, "other")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_missing_path_is_compared_by_its_text()
    {
        var path = Path.Combine(Path.GetTempPath(), "autopilot-missing-" + Guid.NewGuid().ToString("N"), "x");
        Assert.True(SamePathComparer.Same(path, path + Path.DirectorySeparatorChar));
    }
}
