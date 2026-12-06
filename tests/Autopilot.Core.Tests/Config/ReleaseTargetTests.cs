using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

public class ReleaseTargetTests
{
    private static readonly ReleaseCatalog Catalog = new(new ReleasesConfig
    {
        Items =
        [
            new ReleaseConfig { Name = "A", Branch = "release/A", State = ReleaseStates.Current },
            new ReleaseConfig { Name = "B", Branch = "release/B" },
        ],
    });

    [Theory]
    [InlineData(null, null)]
    [InlineData("all", null)]
    [InlineData("", null)]
    [InlineData("current", "A")]
    [InlineData("b", "B")]
    [InlineData("none", "none")]
    [InlineData("gone", null)]
    public void A_count_resolves_its_selection(string? selection, string? expected)
    {
        Assert.Equal(expected, Catalog.Resolve(selection));
    }

    [Fact]
    public void Current_resolves_to_everything_when_no_release_is_current()
    {
        Assert.Null(new ReleaseCatalog(new ReleasesConfig { Items = [new ReleaseConfig { Name = "B", Branch = "b" }] }).Resolve("current"));
    }

    [Theory]
    [InlineData("A", "release/A abc", false)]
    [InlineData("A", "release/B abc", true)]
    [InlineData("A", "main abc", true)]
    [InlineData("A", null, false)]
    [InlineData("A", "", false)]
    [InlineData(null, "main abc", false)]
    [InlineData("gone", "main abc", false)]
    public void Only_a_base_that_is_not_the_task_s_own_release_branch_gets_a_warning(string? release, string? recordedBase, bool warned)
    {
        var warning = Catalog.TargetWarning(release, recordedBase);

        Assert.Equal(warned, warning is not null);
        if (warned)
        {
            Assert.Contains($"release {release}", warning, StringComparison.Ordinal);
        }
    }
}
