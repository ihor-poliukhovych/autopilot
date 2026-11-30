using System.Text.Json.Nodes;

namespace Autopilot.Core.Tools;

/// <summary>How dangerous a tool is. Read is on by default; the others need explicit enablement.</summary>
public enum ToolTier
{
    Read,
    Write,
    Destructive,
}

/// <summary>A typed tool that a connector offers to the agent.</summary>
public sealed class ToolDefinition
{
    public ToolDefinition(
        string name,
        string description,
        JsonNode inputSchema,
        JsonNode outputSchema,
        ToolTier tier,
        Func<JsonNode?, CancellationToken, Task<JsonNode?>> handler)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A tool needs a name.", nameof(name));
        Name = name;
        Description = description ?? throw new ArgumentNullException(nameof(description));
        InputSchema = inputSchema ?? throw new ArgumentNullException(nameof(inputSchema));
        OutputSchema = outputSchema ?? throw new ArgumentNullException(nameof(outputSchema));
        Tier = tier;
        Handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public string Name { get; }
    public string Description { get; }
    public JsonNode InputSchema { get; }
    public JsonNode OutputSchema { get; }
    public ToolTier Tier { get; }
    public Func<JsonNode?, CancellationToken, Task<JsonNode?>> Handler { get; }
}

/// <summary>A connector adds its tools to the registry.</summary>
public interface IToolConnector
{
    string Name { get; }
    void Register(ToolRegistry registry);
}

public enum ToolCallStatus
{
    Ok,
    NotFound,
    Disabled,
    ConfirmationRequired,

    /// <summary>The tool ran and threw. Used in audit records; the exception still reaches the caller.</summary>
    Failed,
}

public sealed record ToolCallResult(ToolCallStatus Status, JsonNode? Output, string? Message)
{
    public bool Succeeded => Status == ToolCallStatus.Ok;
}
