using System.Text.Json.Nodes;
using Autopilot.Core.Tools;

namespace Autopilot.Core.Tests;

public class ToolRegistryTests
{
    private sealed class FakeConnector : IToolConnector
    {
        public int Runs;
        public string Name => "fake";

        public void Register(ToolRegistry registry)
        {
            registry.Add(Make("fake.read", ToolTier.Read));
            registry.Add(Make("fake.write", ToolTier.Write));
            registry.Add(Make("fake.delete", ToolTier.Destructive));
        }

        private ToolDefinition Make(string name, ToolTier tier) => new(
            name, "fake tool", JsonNode.Parse("{\"type\":\"object\"}")!, JsonNode.Parse("{\"type\":\"object\"}")!, tier,
            (_, _) => { Runs++; return Task.FromResult<JsonNode?>(JsonNode.Parse("{\"ok\":true}")); });
    }

    private static (ToolRegistry Registry, FakeConnector Connector) Build()
    {
        var registry = new ToolRegistry();
        var connector = new FakeConnector();
        registry.AddConnector(connector);
        return (registry, connector);
    }

    [Fact]
    public void Tools_are_listed_and_looked_up_by_name_with_their_contract()
    {
        var (r, _) = Build();
        Assert.Equal(new[] { "fake.delete", "fake.read", "fake.write" }, r.List().Select(t => t.Name));
        var (tool, refusal) = r.Lookup("fake.read");
        Assert.Null(refusal);
        Assert.Equal(ToolTier.Read, tool!.Tier);
        Assert.Equal("fake tool", tool.Description);
        Assert.NotNull(tool.InputSchema);
        Assert.NotNull(tool.OutputSchema);
    }

    [Fact]
    public void Duplicate_name_is_rejected_with_a_clear_error()
    {
        var (r, c) = Build();
        var ex = Assert.Throws<InvalidOperationException>(() => c.Register(r));
        Assert.Contains("fake.read", ex.Message);
        Assert.Contains("already registered", ex.Message);
    }

    [Fact]
    public void Only_read_tools_are_enabled_by_default()
    {
        var (r, _) = Build();
        Assert.True(r.IsEnabled("fake.read"));
        Assert.False(r.IsEnabled("fake.write"));
        Assert.False(r.IsEnabled("fake.delete"));
        Assert.Equal(new[] { "fake.read" }, r.ListEnabled().Select(t => t.Name));
    }

    [Theory]
    [InlineData("fake.write")]
    [InlineData("fake.delete")]
    public async Task Disabled_tool_is_refused_and_does_not_run(string name)
    {
        var (r, c) = Build();
        Assert.Equal(ToolCallStatus.Disabled, r.Lookup(name).Refusal!.Status);
        var result = await r.InvokeAsync(name, null, confirmed: true);
        Assert.Equal(ToolCallStatus.Disabled, result.Status);
        Assert.Contains("disabled", result.Message);
        Assert.Equal(0, c.Runs);
    }

    [Fact]
    public async Task Enabling_a_write_tool_lets_it_run_and_disabling_stops_it()
    {
        var (r, c) = Build();
        r.Enable("fake.write");
        var ok = await r.InvokeAsync("fake.write", null);
        Assert.True(ok.Succeeded);
        Assert.Equal(1, c.Runs);
        r.Disable("fake.write");
        Assert.Equal(ToolCallStatus.Disabled, (await r.InvokeAsync("fake.write", null)).Status);
        Assert.Equal(1, c.Runs);
    }

    [Fact]
    public async Task A_read_tool_can_be_disabled()
    {
        var (r, c) = Build();
        r.Disable("fake.read");
        Assert.Equal(ToolCallStatus.Disabled, (await r.InvokeAsync("fake.read", null)).Status);
        Assert.Equal(0, c.Runs);
    }

    [Fact]
    public async Task Destructive_tool_needs_confirmation_even_when_enabled()
    {
        var (r, c) = Build();
        r.Enable("fake.delete");
        var refused = await r.InvokeAsync("fake.delete", null);
        Assert.Equal(ToolCallStatus.ConfirmationRequired, refused.Status);
        Assert.Equal(0, c.Runs);
        var ok = await r.InvokeAsync("fake.delete", null, confirmed: true);
        Assert.True(ok.Succeeded);
        Assert.Equal(1, c.Runs);
    }

    [Fact]
    public async Task Read_tool_runs_without_confirmation()
    {
        var (r, c) = Build();
        var result = await r.InvokeAsync("fake.read", null);
        Assert.True(result.Succeeded);
        Assert.Equal(1, c.Runs);
    }

    [Fact]
    public async Task Unknown_tool_is_refused_clearly()
    {
        var (r, _) = Build();
        var result = await r.InvokeAsync("nope", null);
        Assert.Equal(ToolCallStatus.NotFound, result.Status);
        Assert.Contains("nope", result.Message);
        Assert.Throws<KeyNotFoundException>(() => r.Enable("nope"));
    }
}
