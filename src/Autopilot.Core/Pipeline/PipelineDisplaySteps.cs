namespace Autopilot.Core.Pipeline;

/// <summary>One sub-step of a display step (Verify has dev and prod): a short id and its name.</summary>
public sealed record DisplaySubStep(string Id, string Name);

/// <summary>One step of the pipeline as a person sees it: a lower-case id, the name shown everywhere, and its sub-steps.</summary>
public sealed record DisplayStep(string Id, string Name, IReadOnlyList<DisplaySubStep> SubSteps);

/// <summary>
/// The one list of the steps a person sees, in order: Triage (id <c>intake</c>), Spec, Build, Gate, Merge, Verify, Done (ADR 0095, task 635;
/// ADR 0158). Spec and Verify show only in a project that runs them, so a pipeline usually has five steps. Triage has no
/// sub-step (its who badge sits on the step, ADR 0167) and Review is one of Build. The Gate keeps the id <c>approve</c>. The Web, the UI scripts and the docs
/// read the names from here. This layer also reads the older names that can still arrive from saved filters and addresses:
/// Start, Qualify, Intake, Implement, Review, Approve, Verify dev and Verify prod. <see cref="IdOf"/> reads such a name
/// as the step it is now.
/// </summary>
public static class PipelineDisplaySteps
{
    public const string Intake = "intake";
    public const string Spec = "spec";
    public const string Build = "build";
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
        new(Intake, "Triage", []),
        new(Spec, "Spec", []),
        new(Build, "Build", []),
        new(Approve, "Gate", []),
        new(Merge, "Merge", []),
        new(Verify, "Verify", [new DisplaySubStep(Dev, "dev"), new DisplaySubStep(Prod, "prod")]),
        new(Done, "Done", []),
    ];

    /// <summary>
    /// Old step names and runner names, lower case, and the step each one is read as. Start, Qualify, Implement, Verify dev
    /// and Verify prod are the names before the rename; the rest are the runner's current ids, roles and the
    /// words of a pool slot's stage. The stored values were rewritten (migration 037): this map only reads the old display names.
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

        string[] intake = ["start", "intake", "qualify"];
        string[] build = ["implement", "code", "builder", "setup", "red-test", "red test", "goal-check", "goal check", "conflicts", "review", "reviewer", "second-opinion", "second opinion"];
        string[] approve = ["gate", "approve", "approve-wait"];
        string[] merge = ["draft-pr", "review-guide", "waiting to merge", "merging", "pool-branch", "recheck"];
        string[] verify = ["verify dev", "verify prod"];
        foreach (var (id, names) in new (string, string[])[] { (Intake, intake), (Build, build), (Approve, approve), (Merge, merge), (Verify, verify) })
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
    /// stage with a tail reads by its first words: "build, slice 2 of 4: title" and "review round 2" are Build.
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

        if (text.StartsWith("build,", StringComparison.OrdinalIgnoreCase))
        {
            return Build;
        }

        return text.StartsWith("review round ", StringComparison.OrdinalIgnoreCase) ? Build : null;
    }

    /// <summary>The display name an old or a runner name is shown under, or null for an unknown name.</summary>
    public static string? NameFor(string? name) => NameOf(IdOf(name));
}
