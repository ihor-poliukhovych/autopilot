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
    private readonly IToolAuditSink? _audit;
    private readonly TimeProvider _time;

    public ToolRegistry() : this(null) { }

    /// <param name="audit">Receives a record for every write and destructive tool call, refused ones included.</param>
    /// <param name="time">The clock for audit timestamps; the system clock when null.</param>
    public ToolRegistry(IToolAuditSink? audit, TimeProvider? time = null)
    {
        _audit = audit;
        _time = time ?? TimeProvider.System;
    }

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
        if (tool is null)
        {
            // A disabled write tool is still audited; an unknown name has no tier, so it is not.
            if (_tools.TryGetValue(name, out var known)) Audit(known, refusal!.Status, refusal.Message);
            return refusal!;
        }

        if (tool.Tier == ToolTier.Destructive && !confirmed)
        {
            var needsConfirmation = new ToolCallResult(ToolCallStatus.ConfirmationRequired, null,
                $"Tool '{name}' is destructive and needs an explicit confirmation for this call.");
            Audit(tool, needsConfirmation.Status, needsConfirmation.Message);
            return needsConfirmation;
        }

        JsonNode? output;
        try
        {
            output = await tool.Handler(input, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Audit(tool, ToolCallStatus.Failed, ex.Message);
            throw;
        }

        Audit(tool, ToolCallStatus.Ok, null);
        return new ToolCallResult(ToolCallStatus.Ok, output, null);
    }

    /// <summary>Writes an audit record for write and destructive tools; read tools are not audited.</summary>
    private void Audit(ToolDefinition tool, ToolCallStatus status, string? message)
    {
        if (_audit is null || tool.Tier == ToolTier.Read) return;
        _audit.Record(new ToolAuditEntry(tool.Name, tool.Tier, _time.GetUtcNow(), status, message));
    }
}
