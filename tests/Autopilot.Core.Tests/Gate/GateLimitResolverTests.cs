using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

public class GateLimitResolverTests
{
    private static readonly GateConfig Project = new() { MaxFilesChanged = 10, MaxSourceLinesChanged = 200 };

    [Fact]
    public void Pool_files_value_wins()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxFilesChanged: 3), Project);
        Assert.Equal(3, r.MaxFilesChanged);
        Assert.True(r.MaxFilesChangedFromPool);
    }

    [Fact]
    public void Pool_source_value_wins()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxSourceLinesChanged: 50), Project);
        Assert.Equal(50, r.MaxSourceLinesChanged);
        Assert.True(r.MaxSourceLinesChangedFromPool);
    }

    [Fact]
    public void Empty_pool_values_use_the_project()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(), Project);
        Assert.Equal((10, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxFilesChangedFromPool || r.MaxSourceLinesChangedFromPool);
    }

    [Fact]
    public void Neither_set_uses_built_in_defaults()
    {
        var r = GateLimitResolver.Resolve(null, null);
        Assert.Equal((6, 150), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxFilesChangedFromPool);
    }

    [Fact]
    public void Mixed_limits_resolve_independently()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxFilesChanged: 2), Project);
        Assert.Equal((2, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.True(r.MaxFilesChangedFromPool);
        Assert.False(r.MaxSourceLinesChangedFromPool);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    public void Non_positive_pool_values_are_ignored_and_fall_back_to_the_project(int bad)
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(bad, bad), Project);
        Assert.Equal((10, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxFilesChangedFromPool || r.MaxSourceLinesChangedFromPool);
    }

    [Fact]
    public void Task_override_wins_over_pool_and_project()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxFilesChanged: 3), Project, new TaskGateOverride(40, 1500));
        Assert.Equal((40, 1500), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.True(r.MaxFilesChangedFromTask && r.MaxSourceLinesChangedFromTask);
        Assert.False(r.MaxFilesChangedFromPool);
    }

    [Fact]
    public void Partial_task_override_leaves_the_other_limit_to_the_project()
    {
        var r = GateLimitResolver.Resolve(null, Project, new TaskGateOverride(MaxFilesChanged: 40));
        Assert.Equal((40, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxSourceLinesChangedFromTask);
    }

    [Fact]
    public void Built_in_defaults_are_unchanged()
    {
        var g = new GateConfig();
        Assert.Equal((6, 150), (g.MaxFilesChanged, g.MaxSourceLinesChanged));
    }

    [Fact]
    public void Parser_reads_the_gate_line_from_the_first_lines()
    {
        var r = TaskGateOverrideParser.Parse("Gate: files=40 source=1500 tests=2000\n\nDo the thing", GateOverrideSource.Human);
        Assert.Equal(new TaskGateOverride(40, 1500, 2000), r.Override);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Parser_ignores_a_gate_line_after_the_first_lines()
    {
        var body = string.Join("\n", Enumerable.Repeat("text", 6)) + "\nGate: files=40";
        Assert.True(TaskGateOverrideParser.Parse(body, GateOverrideSource.Master).Override.IsEmpty);
    }

    [Theory]
    [InlineData("Gate: files=0")]
    [InlineData("Gate: files=-3")]
    [InlineData("Gate: files=abc")]
    [InlineData("Gate: files=")]
    public void Parser_drops_an_invalid_value_and_warns(string body)
    {
        var r = TaskGateOverrideParser.Parse(body, GateOverrideSource.Human);
        Assert.Null(r.Override.MaxFilesChanged);
        Assert.Single(r.Warnings);
    }

    [Fact]
    public void Parser_ignores_an_override_written_by_the_agent()
    {
        var r = TaskGateOverrideParser.Parse("Gate: files=400", GateOverrideSource.Agent);
        Assert.True(r.Override.IsEmpty);
        Assert.Single(r.Warnings);
    }
}
