namespace Autopilot.Core.Pipeline;

/// <summary>One sub-step of a display step (Verify has dev and prod): a short id and its name.</summary>
public sealed record DisplaySubStep(string Id, string Name);

/// <summary>One step of the pipeline as a person sees it: a lower-case id, the name shown everywhere, and its sub-steps.</summary>
public sealed record DisplayStep(string Id, string Name, IReadOnlyList<DisplaySubStep> SubSteps);

/// <summary>
/// The one list of the steps a person sees, in order: Intake, Triage, Spec, Build, Review, Approve, Merge, Verify, Done
/// (ADR 0095, task 635). The Web, the UI scripts and the docs read the names from here. It is a display layer: the runner's
/// own stage ids (<see cref="PipelineRegistry"/>), <c>RunState</c>, the <c>Qualify*Step</c> classes and the agent run roles
/// keep their names, so stored data needs no migration. <see cref="IdOf"/> reads an old or a runner name as the new step.
/// </summary>
public static class PipelineDisplaySteps
{
    public const string Intake = "intake";
    public const string Triage = "triage";
    public const string Spec = "spec";
    public const string Build = "build";
    public const string Review = "review";
    public const string Approve = "approve";
    public const string Merge = "merge";
    public const string Verify = "verify";
    public const string Done = "done";

    /// <summary>The sub-step ids of Verify, in the order a person checks them.</summary>
    public const string Dev = "dev";
    public const string Prod = "prod";

    /// <summary>The steps in order.</summary>
    public static readonly IReadOnlyList<DisplayStep> All =
    [
        new(Intake, "Intake", []),
        new(Triage, "Triage", []),
        new(Spec, "Spec", []),
        new(Build, "Build", []),
        new(Review, "Review", []),
        new(Approve, "Approve", []),
        new(Merge, "Merge", []),
        new(Verify, "Verify", [new DisplaySubStep(Dev, "dev"), new DisplaySubStep(Prod, "prod")]),
        new(Done, "Done", []),
    ];

    /// <summary>
    /// Old step names and runner names, lower case, and the step each one is read as. Start, Qualify, Implement, Verify dev
    /// and Verify prod are the names before the rename; the rest are the runner's stage ids, the agent run roles and the
    /// words of a pool slot's stage. Nothing stored is rewritten: only the reading goes through this map.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Aliases = BuildAliases();

    private static Dictionary<string, string> BuildAliases()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in All)
        {
            map[step.Id] = step.Id;
            map[step.Name] = step.Id;
        }

        string[] intake = ["start"];
        string[] triage = ["qualify"];
        string[] build = ["implement", "implementer", "setup", "red-test", "red test", "goal-check", "goal check", "conflicts"];
        string[] review = ["reviewer", "second-opinion", "second opinion"];
        string[] approve = ["gate", "publish"];
        string[] merge = ["waiting to merge", "merging"];
        string[] verify = ["verify dev", "verify prod"];
        foreach (var (id, names) in new (string, string[])[] { (Intake, intake), (Triage, triage), (Build, build), (Review, review), (Approve, approve), (Merge, merge), (Verify, verify) })
        {
            foreach (var name in names)
            {
                map[name] = id;
            }
        }

        return map;
    }

    /// <summary>The step with this id (exact id, case-insensitive), or null.</summary>
    public static DisplayStep? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The display name of a step id, or null for an unknown id.</summary>
    public static string? NameOf(string? id) => Find(id)?.Name;

    /// <summary>
    /// The id of the step an old or a runner name stands for, ignoring case; null for a name nobody knows. A pool slot's
    /// stage with a tail reads by its first words: "implementer, slice 2 of 4: title" is Build and "reviewer round 2" is Review.
    /// </summary>
    public static string? IdOf(string? name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (Aliases.TryGetValue(text, out var id))
        {
            return id;
        }

        if (text.StartsWith("implementer,", StringComparison.OrdinalIgnoreCase))
        {
            return Build;
        }

        return text.StartsWith("reviewer round ", StringComparison.OrdinalIgnoreCase) ? Review : null;
    }

    /// <summary>The display name an old or a runner name is shown under, or null for an unknown name.</summary>
    public static string? NameFor(string? name) => NameOf(IdOf(name));
}
