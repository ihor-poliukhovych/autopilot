using System.Text.Json.Nodes;

namespace Autopilot.Core.Tools;

/// <summary>
/// Holds the tools connectors offer and the enable list. Read tools are enabled by default;
/// write and destructive tools stay disabled until enabled. Destructive tools also need a
/// per-call confirmation.
/// </summary>
public sealed class ToolRegistry
{
    private readonly Dictionary<string, ToolDefinition> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _overrides = new(StringComparer.Ordinal);

    public void Add(ToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (!_tools.TryAdd(tool.Name, tool))
            throw new InvalidOperationException($"A tool named '{tool.Name}' is already registered.");
    }

    public void AddConnector(IToolConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        connector.Register(this);
    }

    /// <summary>All registered tools, enabled or not, ordered by name.</summary>
    public IReadOnlyList<ToolDefinition> List() =>
        _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

    /// <summary>Only the tools that are currently enabled.</summary>
    public IReadOnlyList<ToolDefinition> ListEnabled() =>
        List().Where(t => IsEnabled(t.Name)).ToList();

    public bool IsEnabled(string name)
    {
        if (!_tools.TryGetValue(name, out var tool)) return false;
        return _overrides.TryGetValue(name, out var on) ? on : tool.Tier == ToolTier.Read;
    }

    public void Enable(string name) => SetEnabled(name, true);

    public void Disable(string name) => SetEnabled(name, false);

    private void SetEnabled(string name, bool on)
    {
        if (!_tools.ContainsKey(name))
            throw new KeyNotFoundException($"No tool named '{name}' is registered.");
        _overrides[name] = on;
    }

    /// <summary>Looks up a tool by name. Returns a refusal when it is unknown or disabled.</summary>
    public (ToolDefinition? Tool, ToolCallResult? Refusal) Lookup(string name)
    {
        if (!_tools.TryGetValue(name, out var tool))
            return (null, new ToolCallResult(ToolCallStatus.NotFound, null, $"No tool named '{name}' is registered."));
        if (!IsEnabled(name))
            return (null, new ToolCallResult(ToolCallStatus.Disabled, null,
                $"Tool '{name}' ({tool.Tier}) is disabled. Enable it in the project settings first."));
        return (tool, null);
    }

    public async Task<ToolCallResult> InvokeAsync(
        string name, JsonNode? input, bool confirmed = false, CancellationToken ct = default)
    {
        var (tool, refusal) = Lookup(name);
        if (tool is null) return refusal!;
        if (tool.Tier == ToolTier.Destructive && !confirmed)
            return new ToolCallResult(ToolCallStatus.ConfirmationRequired, null,
                $"Tool '{name}' is destructive and needs an explicit confirmation for this call.");
        var output = await tool.Handler(input, ct).ConfigureAwait(false);
        return new ToolCallResult(ToolCallStatus.Ok, output, null);
    }
}
