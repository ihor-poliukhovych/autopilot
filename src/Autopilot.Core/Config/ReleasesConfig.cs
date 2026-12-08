namespace Autopilot.Core.Config;

/// <summary>The states a release can be in. At most one release is current.</summary>
public static class ReleaseStates
{
    public const string Current = "current";
    public const string Upcoming = "upcoming";
    public const string Shipped = "shipped";

    public static IReadOnlyList<string> All { get; } = [Current, Upcoming, Shipped];
}

/// <summary>One release of a project: a name, the branch its work targets, an optional tracker iteration, optional dates and a state.</summary>
public sealed record ReleaseConfig
{
    /// <summary>The name shown in the selector and kept on a task (label <c>release:name</c>). Unique in the project.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The branch the release's agent branches start from and its draft pull requests target.</summary>
    public string Branch { get; init; } = string.Empty;

    /// <summary>A tracker iteration or sprint path whose tasks belong to this release (matched on the whole path or its last segment). Unset: only a label puts a task here.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Iteration { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? Start { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? End { get; init; }

    /// <summary><see cref="ReleaseStates.All"/>.</summary>
    public string State { get; init; } = ReleaseStates.Upcoming;
}

/// <summary>The releases a project defines by hand. Empty: the project has no release and everything works as before.</summary>
public sealed record ReleasesConfig
{
    public IReadOnlyList<ReleaseConfig> Items { get; init; } = [];

    /// <summary>The release a new local task gets when none is given. Unset: new tasks have no release.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultForNewTasks { get; init; }

    /// <summary>
    /// A git ref glob with one <c>*</c>, for example <c>release/*</c>. Every branch of <c>origin</c> that matches becomes an
    /// upcoming release named by the part the <c>*</c> matched. Unset (the default): releases are only the ones defined by hand.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchPattern { get; init; }
}
