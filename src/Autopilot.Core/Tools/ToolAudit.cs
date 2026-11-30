namespace Autopilot.Core.Tools;

/// <summary>
/// One audit record for a write or destructive tool call, including refused and failed calls.
/// It holds no tool input or output, so secrets passed to or returned by a tool never land here.
/// </summary>
public sealed record ToolAuditEntry(string ToolName, ToolTier Tier, DateTimeOffset Timestamp, ToolCallStatus Status, string? Message);

/// <summary>Where the registry writes its audit records. Tests and other features pass their own sink.</summary>
public interface IToolAuditSink
{
    void Record(ToolAuditEntry entry);
}

/// <summary>An audit sink that forwards each record to a delegate.</summary>
public sealed class DelegateToolAuditSink(Action<ToolAuditEntry> record) : IToolAuditSink
{
    private readonly Action<ToolAuditEntry> _record = record ?? throw new ArgumentNullException(nameof(record));

    public void Record(ToolAuditEntry entry) => _record(entry);
}
