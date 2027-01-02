using Autopilot.Core.Diff;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c11: the diff parser reads a file name that itself holds " b/".</summary>
public sealed class DiffHeaderNameTests
{
    [Fact]
    public void A_name_that_holds_a_space_and_b_slash_is_read_whole_and_a_rename_still_has_two_names()
    {
        const string diff = "diff --git a/docs/x b/y.md b/docs/x b/y.md\nindex 1111111..2222222 100644\n--- a/docs/x b/y.md\n+++ b/docs/x b/y.md\n@@ -1 +1 @@\n-old\n+new\n"
            + "diff --git a/old.md b/new.md\nsimilarity index 90%\nrename from old.md\nrename to new.md\n";

        var files = UnifiedDiffParser.Parse(diff);

        Assert.Equal(2, files.Count);
        Assert.Equal("docs/x b/y.md", files[0].Path);
        Assert.Equal("docs/x b/y.md", files[0].OldPath);
        Assert.Equal("new.md", files[1].Path);
        Assert.Equal("old.md", files[1].OldPath);
    }
}
