namespace Autopilot.Core.Pipeline;

/// <summary>A named, ordered set of stages a project can pick as its pipeline strategy.</summary>
public sealed record PipelineDefinition(string Id, string Name, string Description, IReadOnlyList<PipelineStage> Stages)
{
    /// <summary>Every step of every stage, in order.</summary>
    public IEnumerable<PipelineStep> Steps => Stages.SelectMany(s => s.Steps);
}

/// <summary>One stage of a pipeline: an ordered list of steps.</summary>
public sealed record PipelineStage(string Id, string Name, IReadOnlyList<PipelineStep> Steps);

/// <summary>One step: an id, a display name and parameters such as review rounds or gate size limits.</summary>
public sealed record PipelineStep(string Id, string Name, IReadOnlyDictionary<string, string> Parameters)
{
    public PipelineStep(string id, string name)
        : this(id, name, new Dictionary<string, string>())
    {
    }
}
