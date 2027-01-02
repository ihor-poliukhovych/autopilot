using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c01: an entry that starts with "!" names what a task leaves out.</summary>
public sealed class TaskPathExclusionTests
{
    [Fact]
    public void An_exclusion_is_never_an_overlapping_pattern()
    {
        Assert.False(PathOverlap.Overlaps(["src/a/**", "!**/*Auth*.cs"], ["src/b/**", "!**/*Auth*.cs"]));
        Assert.False(PathOverlap.Overlaps(["!src/a/**"], ["src/a/x.cs"]));
    }

    [Fact]
    public void A_real_overlap_is_still_found_next_to_an_exclusion()
    {
        var pair = PathOverlap.Find(["!**/*Auth*.cs", "src/a/**"], ["!**/*Auth*.cs", "src/a/z.cs"]);

        Assert.Equal(("src/a/**", "src/a/z.cs"), pair!.Value);
    }
}
