namespace Autopilot.Core.Config;

/// <summary>
/// Marks a setting that is stored, read and checked, but that no behaviour acts on yet (ADR 0186). The Settings page hides it and the
/// generated settings reference lists it as planned. Remove the mark in the change that gives the setting behaviour; a convention
/// test fails for a marked setting that something already reads, and for an unmarked one that nothing reads.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class PlannedSettingAttribute(string reason) : Attribute
{
    /// <summary>Why the setting does nothing yet, in one sentence.</summary>
    public string Reason { get; } = reason;
}
