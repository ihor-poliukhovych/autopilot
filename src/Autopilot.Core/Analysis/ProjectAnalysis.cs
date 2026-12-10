using System.Text.Json;
using System.Text.Json.Serialization;

namespace Autopilot.Core.Analysis;

/// <summary>
/// Everything <see cref="ProjectAnalyzer"/> found out about a folder. Every value says which file or rule
/// produced it and how sure the analyzer is, so a person can check it before it is used.
/// </summary>
public sealed record ProjectAnalysis
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The folder that was analyzed (full path).</summary>
    public required string Folder { get; init; }

    public bool IsGitRepository { get; init; }

    /// <summary>The top-level folder of the git repository. This is where the project's settings and worktrees point.</summary>
    public Detected? GitRoot { get; init; }

    public IReadOnlyList<RemoteInfo> Remotes { get; init; } = [];

    /// <summary>
    /// The remote the analysis used (ADR 0145): the one the base branch tracks, else origin, else the only remote.
    /// It is saved in the settings only when it is not origin.
    /// </summary>
    public string Remote { get; init; } = "origin";

    /// <summary>The repository's git <c>user.name</c> and <c>user.email</c>, offered as the agent's commit author. Null when either is unset.</summary>
    public Autopilot.Core.Git.GitIdentity? GitAuthor { get; init; }

    public required Detected BaseBranch { get; init; }

    /// <summary>Every branch that could be the base branch, best first.</summary>
    public IReadOnlyList<string> BaseBranchCandidates { get; init; } = [];

    /// <summary>Where the files were read: the base branch ref (for example origin/develop), or "working tree" before the first commit.</summary>
    public Detected? ReadFrom { get; init; }

    public IReadOnlyList<DetectedStack> Stacks { get; init; } = [];

    public Detected? Build { get; init; }

    public Detected? Test { get; init; }

    /// <summary>The proposed commands.setup (Python venv plus pip install, Node frozen install); null for .NET and the rest.</summary>
    public Detected? Setup { get; init; }

    /// <summary>
    /// Lint, type check and format check commands found next to the build. They are already part of
    /// <see cref="Build"/> (run after it, in the same command); listed here so a person sees each one and its evidence.
    /// </summary>
    public IReadOnlyList<Detected> Checks { get; init; } = [];

    public IReadOnlyList<Detected> WritablePaths { get; init; } = [];

    public IReadOnlyList<Detected> RiskPaths { get; init; } = [];

    /// <summary>Shell command prefixes the implementer may run, derived from the stacks (package manager, scripts, tools).</summary>
    public IReadOnlyList<Detected> AgentCommands { get; init; } = [];

    /// <summary>Glob patterns that mark a test file for the gate, derived from the stacks and the files that exist.</summary>
    public IReadOnlyList<Detected> TestPaths { get; init; } = [];

    /// <summary>The tools the project needs on the machine, with the version range the repository asks for.</summary>
    public IReadOnlyList<ToolRequirement> Tools { get; init; } = [];

    /// <summary>
    /// Rule and context documents found on the base commit, best first, each with its size and a short preview.
    /// They are suggestions only: a person selects which ones go into the project's context list.
    /// </summary>
    public IReadOnlyList<ContextDocument> Context { get; init; } = [];

    /// <summary><c>local</c> or <c>azure-devops</c>.</summary>
    public required Detected TaskSource { get; init; }

    /// <summary>Set when a remote points at Azure DevOps.</summary>
    public AzureDevOpsGuess? AzureDevOps { get; init; }

    public required Detected Key { get; init; }

    public required Detected DisplayName { get; init; }

    /// <summary>What only the person can give or confirm.</summary>
    public IReadOnlyList<NeedsInput> NeedsInput { get; init; } = [];

    /// <summary>Things that are worth knowing but do not stop anything.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

/// <summary>Azure DevOps settings read from a remote's address.</summary>
public sealed record AzureDevOpsGuess(Detected OrganizationUrl, Detected Project, Detected Repository);
