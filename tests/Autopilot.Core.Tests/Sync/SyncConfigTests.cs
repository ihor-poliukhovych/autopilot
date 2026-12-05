using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Sync;

public sealed class SyncConfigTests
{
    [Fact]
    public void Sync_is_off_when_not_set()
    {
        var config = ConfigLoader.Parse("{}");

        Assert.False(config.Sync.OnChange.Enabled);
        Assert.Null(config.Sync.OnChange.Command);
        Assert.Empty(config.Sync.OnChange.Events);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void Sync_on_change_with_a_command_and_events_loads_and_validates()
    {
        var config = ConfigLoader.Parse("""{ "sync": { "onChange": { "command": "node sync.js", "events": ["queued", "needs-human", "failed"] } } }""");

        Assert.Equal("node sync.js", config.Sync.OnChange.Command);
        Assert.Equal(["queued", "needs-human", "failed"], config.Sync.OnChange.Events);
        Assert.True(config.Sync.OnChange.Enabled);
        Assert.True(config.Sync.OnChange.Wants("queued"));
        Assert.False(config.Sync.OnChange.Wants("done"));
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void Every_documented_event_is_accepted()
    {
        var events = string.Join(", ", SyncEvents.All.Select(e => $"\"{e}\""));
        var config = ConfigLoader.Parse($$"""{ "sync": { "onChange": { "command": "x", "events": [{{events}}] } } }""");

        Assert.Equal(7, SyncEvents.All.Count);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void An_unknown_event_is_a_problem()
    {
        var config = ConfigLoader.Parse("""{ "sync": { "onChange": { "command": "x", "events": ["queued", "exploded"] } } }""");

        Assert.Contains(ConfigLoader.Validate(config), p => p.Contains("exploded") && p.Contains("sync.onChange.events"));
    }

    [Fact]
    public void A_command_without_events_is_a_problem()
    {
        var config = ConfigLoader.Parse("""{ "sync": { "onChange": { "command": "x" } } }""");

        Assert.Contains(ConfigLoader.Validate(config), p => p.Contains("sync.onChange.events is empty"));
    }

    [Fact]
    public void Events_without_a_command_are_a_problem()
    {
        var config = ConfigLoader.Parse("""{ "sync": { "onChange": { "events": ["queued"] } } }""");

        Assert.Contains(ConfigLoader.Validate(config), p => p.Contains("sync.onChange.command is empty"));
    }
}
