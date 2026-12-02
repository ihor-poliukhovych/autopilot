using Autopilot.Core.Config;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests;

/// <summary>Task 269, slice 3: the integration branch name of a group run includes the group id; a whole-pool run keeps its name.</summary>
public sealed class GroupBranchNameTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_group_name_has_the_group_id_and_differs_from_the_whole_pool_name()
    {
        var integration = new IntegrationConfig();
        var date = Now.ToLocalTime().ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

        var group = IntegrationService.GroupBranchName(integration, 42, Now);

        Assert.Equal($"integration/{date}-group-42", group);
        Assert.NotEqual(IntegrationService.GroupBranchName(integration, 43, Now), group);
    }

    [Fact]
    public void A_configured_template_keeps_its_shape_in_a_group_name()
    {
        var integration = new IntegrationConfig { Branch = "integration/nightly" };

        Assert.Equal("integration/nightly-group-7", IntegrationService.GroupBranchName(integration, 7, Now));
    }
}
